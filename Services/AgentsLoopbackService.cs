using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using MyNotch.Models;

namespace MyNotch.Services;

/// <summary>
/// Tracks live AI coding agents (Claude Code, Codex, Antigravity, Gemini CLI, Cursor, VS Code)
/// via local process/window detection, agent-events.jsonl watcher, and loopback HTTP endpoints (127.0.0.1:47823 /agent, /notify, /tile).
/// </summary>
public sealed class AgentsLoopbackService : IDisposable
{
    private const int SW_RESTORE = 9;
    private static readonly TimeSpan ActiveSessionWindow = TimeSpan.FromSeconds(18);
    private static readonly TimeSpan RecentDoneWindow = TimeSpan.FromMinutes(45);
    private static readonly TimeSpan StaleHookWorkingWindow = TimeSpan.FromSeconds(240);
    private static readonly string EventsFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "MyNotch",
        "agent-events.jsonl");

    private readonly Dispatcher _dispatcher;
    private readonly List<AgentStatusItem> _agents = new();
    private readonly Dictionary<string, DateTimeOffset> _dismissedVersions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _lastNotifiedCompletionAt = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _pollTimer;
    private HttpListener? _listener;
    private FileSystemWatcher? _eventsWatcher;
    private long _eventsFileOffset;
    private CancellationTokenSource? _cts;
    private int _port = 47823;
    private bool _enabled = true;
    private bool _tabVisible;
    private bool _baselineCaptured;
    private int _refreshRunning;
    private bool _disposed;

    public AgentsState Current { get; private set; } = AgentsState.Empty;
    public event Action<AgentsState>? StateChanged;
    public event Action<AgentStatusItem>? AgentCompleted;
    public event Action<string, string, string>? CustomNotifyReceived;

    public AgentsLoopbackService(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _pollTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromSeconds(5.5)
        };
        _pollTimer.Tick += (_, _) =>
        {
            PruneStaleWorkingAgents();
            RefreshLocalAgents();
        };
        StartEventsWatcher();
        RefreshLocalAgents();
    }

    public void SetAgentsTabVisible(bool visible)
    {
        if (_disposed || _tabVisible == visible) return;
        _tabVisible = visible;
        UpdatePollSchedule();
        if (visible)
        {
            PruneStaleWorkingAgents();
            RefreshLocalAgents();
        }
    }

    private void UpdatePollSchedule()
    {
        if (_disposed)
        {
            _pollTimer.Stop();
            return;
        }
        bool hasWorking = _agents.Any(a => a.Status != AgentRunStatus.Done);
        bool shouldRun = _tabVisible || _enabled || hasWorking;
        if (!shouldRun)
        {
            _pollTimer.Stop();
            return;
        }
        _pollTimer.Interval = _tabVisible
            ? TimeSpan.FromSeconds(2.5)
            : (hasWorking ? TimeSpan.FromSeconds(4.0) : TimeSpan.FromSeconds(10.0));
        if (!_pollTimer.IsEnabled) _pollTimer.Start();
    }

    public void UpdateConfig(bool enabled, int port)
    {
        int targetPort = Math.Clamp(port, 1024, 65535);
        if (_enabled == enabled && _port == targetPort && (_listener is not null) == enabled)
        {
            if (_eventsWatcher is not null)
            {
                _eventsWatcher.EnableRaisingEvents = !_disposed && _enabled;
            }
            UpdatePollSchedule();
            return;
        }

        _enabled = enabled;
        _port = targetPort;
        StopListener();

        if (_eventsWatcher is not null)
        {
            _eventsWatcher.EnableRaisingEvents = !_disposed && _enabled;
        }

        if (_enabled && !_disposed)
        {
            StartListener();
        }
        UpdatePollSchedule();
    }

    public void RefreshLocalAgents()
    {
        if (_disposed || Interlocked.CompareExchange(ref _refreshRunning, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            List<ScannedAgentSession> scanned = new();
            try
            {
                scanned = ScanLocalAgentState();
            }
            catch
            {
            }
            finally
            {
                Interlocked.Exchange(ref _refreshRunning, 0);
            }

            if (_disposed) return;
            _ = _dispatcher.BeginInvoke(() =>
            {
                if (_disposed) return;
                ApplyScannedSessions(scanned);
            });
        });
    }

    private void ApplyScannedSessions(List<ScannedAgentSession> scanned)
    {
        DateTimeOffset now = DateTimeOffset.Now;
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var newlyCompleted = new List<AgentStatusItem>();
        bool changed = false;

        foreach (ScannedAgentSession s in scanned)
        {
            seenIds.Add(s.Id);

            if (s.Status == AgentRunStatus.Done &&
                _dismissedVersions.TryGetValue(s.Id, out DateTimeOffset dismissedAt) &&
                s.UpdatedAt <= dismissedAt.AddSeconds(1))
            {
                continue;
            }

            int idx = _agents.FindIndex(a => string.Equals(a.Id, s.Id, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                AgentStatusItem cur = _agents[idx];
                bool hookIsNewer = cur.Id.StartsWith("codex:", StringComparison.OrdinalIgnoreCase) &&
                                   cur.UpdatedAt > s.UpdatedAt.AddSeconds(2) &&
                                   s.Status != AgentRunStatus.Done;
                if (hookIsNewer)
                {
                    if (s.ProcessId > 0 && cur.ProcessId != s.ProcessId)
                    {
                        _agents[idx] = cur with { ProcessId = s.ProcessId };
                        changed = true;
                    }
                    continue;
                }

                DateTimeOffset started = cur.Status == AgentRunStatus.Done && s.Status == AgentRunStatus.Working
                    ? (s.StartedAt > DateTimeOffset.MinValue ? s.StartedAt : now)
                    : (s.StartedAt > DateTimeOffset.MinValue ? s.StartedAt : cur.StartedAt);
                AgentStatusItem updated = new(
                    s.Id,
                    s.Name,
                    s.ActionText,
                    s.Workspace,
                    s.Status,
                    s.UpdatedAt,
                    started,
                    s.ProcessId > 0 ? s.ProcessId : cur.ProcessId);

                if (cur != updated)
                {
                    _agents[idx] = updated;
                    changed = true;
                    if (_baselineCaptured && cur.Status != AgentRunStatus.Done && updated.Status == AgentRunStatus.Done)
                    {
                        newlyCompleted.Add(updated);
                    }
                }
            }
            else
            {
                DateTimeOffset started = s.StartedAt > DateTimeOffset.MinValue ? s.StartedAt : s.UpdatedAt;
                var added = new AgentStatusItem(
                    s.Id,
                    s.Name,
                    s.ActionText,
                    s.Workspace,
                    s.Status,
                    s.UpdatedAt,
                    started,
                    s.ProcessId);
                _agents.Add(added);
                changed = true;
                if (_baselineCaptured &&
                    added.Status == AgentRunStatus.Done &&
                    !IsIdleOrEndedAction(added.ActionText) &&
                    (now - added.UpdatedAt) <= TimeSpan.FromSeconds(25))
                {
                    newlyCompleted.Add(added);
                }
            }
        }

        // Remove previously auto-scanned items that have expired beyond RecentDoneWindow or exited when idle.
        for (int i = _agents.Count - 1; i >= 0; i--)
        {
            AgentStatusItem item = _agents[i];
            if (item.Id.StartsWith("local:", StringComparison.OrdinalIgnoreCase) && !seenIds.Contains(item.Id))
            {
                _agents.RemoveAt(i);
                changed = true;
            }
        }

        bool pruned = PruneStaleWorkingAgentsInternal(newlyCompleted);
        _baselineCaptured = true;
        UpdatePollSchedule();

        if (pruned || changed || (Current.Agents.Count == 0 && _agents.Count == 0))
        {
            PublishState();
        }

        foreach (AgentStatusItem doneItem in newlyCompleted)
        {
            EmitAgentCompletedIfFresh(doneItem);
        }
    }

    private void PruneStaleWorkingAgents()
    {
        if (_disposed) return;
        var completed = new List<AgentStatusItem>();
        if (PruneStaleWorkingAgentsInternal(completed))
        {
            PublishState();
            foreach (AgentStatusItem doneItem in completed)
            {
                EmitAgentCompletedIfFresh(doneItem);
            }
        }
    }

    private bool PruneStaleWorkingAgentsInternal(List<AgentStatusItem>? completedOut = null)
    {
        bool changed = false;
        DateTimeOffset now = DateTimeOffset.Now;
        for (int i = 0; i < _agents.Count; i++)
        {
            AgentStatusItem item = _agents[i];
            if (item.Status != AgentRunStatus.Working) continue;

            if (item.ProcessId > 0 && !IsProcessAlive(item.ProcessId))
            {
                var ended = item with
                {
                    Status = AgentRunStatus.Done,
                    ActionText = "Session ended",
                    UpdatedAt = now
                };
                _agents[i] = ended;
                changed = true;
                continue;
            }

            if (now - item.UpdatedAt > StaleHookWorkingWindow)
            {
                var idle = item with
                {
                    Status = AgentRunStatus.Done,
                    ActionText = "Session idle",
                    UpdatedAt = item.UpdatedAt
                };
                _agents[i] = idle;
                changed = true;
            }
        }
        return changed;
    }

    private static bool IsIdleOrEndedAction(string? actionText) =>
        string.Equals(actionText, "Session idle", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(actionText, "Turn idle", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(actionText, "Session ended", StringComparison.OrdinalIgnoreCase);

    private void EmitAgentCompletedIfFresh(AgentStatusItem item)
    {
        if (item.Status != AgentRunStatus.Done || IsIdleOrEndedAction(item.ActionText)) return;
        if (_lastNotifiedCompletionAt.TryGetValue(item.Id, out DateTimeOffset prevAt) &&
            Math.Abs((item.UpdatedAt - prevAt).TotalSeconds) < 2.0)
        {
            return;
        }
        _lastNotifiedCompletionAt[item.Id] = item.UpdatedAt;
        AgentCompleted?.Invoke(item);
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using Process p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch
        {
            return false;
        }
    }

    internal static List<ScannedAgentSession> ScanLocalAgentState(DateTimeOffset? referenceNow = null)
    {
        DateTimeOffset now = referenceNow ?? DateTimeOffset.Now;
        var results = new List<ScannedAgentSession>();
        Dictionary<string, int> processPids = FindAgentProcessPids();

        ScanCodexSessions(now, processPids.GetValueOrDefault("codex"), results);
        ScanClaudeSessions(now, processPids.GetValueOrDefault("claude"), results);
        ScanAntigravitySessions(now, processPids.GetValueOrDefault("antigravity"), results);

        return results;
    }

    private static Dictionary<string, int> FindAgentProcessPids()
    {
        var pids = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (Process p in Process.GetProcesses())
            {
                try
                {
                    string name = p.ProcessName;
                    if (name.Equals("codex", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!pids.ContainsKey("codex") || p.MainWindowHandle != 0) pids["codex"] = p.Id;
                    }
                    else if (name.Equals("claude", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!pids.ContainsKey("claude") || p.MainWindowHandle != 0) pids["claude"] = p.Id;
                    }
                    else if (name.Equals("Antigravity", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!pids.ContainsKey("antigravity") || p.MainWindowHandle != 0) pids["antigravity"] = p.Id;
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }
        return pids;
    }

    private static void ScanCodexSessions(DateTimeOffset now, int codexPid, List<ScannedAgentSession> results)
    {
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "sessions");
        if (!Directory.Exists(root)) return;

        foreach (FileInfo file in EnumerateRecentJsonlFiles(root, now - RecentDoneWindow, maxCount: 3))
        {
            ScannedAgentSession? parsed = ParseCodexSessionFile(file, now, codexPid);
            if (parsed is not null) results.Add(parsed);
        }
    }

    internal static ScannedAgentSession? ParseCodexSessionFile(FileInfo file, DateTimeOffset now, int codexPid)
    {
        try
        {
            DateTimeOffset lastWrite = new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero).ToLocalTime();
            TimeSpan age = now - lastWrite;
            if (age > RecentDoneWindow) return null;

            string? sessionId = null;
            string workspace = "local";
            DateTimeOffset startedAt = lastWrite;
            string? lastEventType = null;
            string? lastToolName = null;
            bool turnCompleted = false;
            bool turnAborted = false;

            foreach (string line in ReadHeadAndTailLines(file.FullName, headLines: 4, tailBytes: 32768))
            {
                if (string.IsNullOrWhiteSpace(line) || !line.TrimStart().StartsWith('{')) continue;
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(line);
                    JsonElement root = doc.RootElement;
                    string? rowType = root.TryGetProperty("type", out JsonElement rt) ? rt.GetString() : null;
                    if (!root.TryGetProperty("payload", out JsonElement payload) || payload.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    if (string.Equals(rowType, "session_meta", StringComparison.Ordinal))
                    {
                        if (payload.TryGetProperty("id", out JsonElement idEl)) sessionId ??= idEl.GetString();
                        if (payload.TryGetProperty("cwd", out JsonElement cwdEl))
                        {
                            string ws = ExtractFolderName(cwdEl.GetString(), workspace);
                            if (!string.IsNullOrEmpty(ws)) workspace = ws;
                        }
                    }
                    else if (string.Equals(rowType, "turn_context", StringComparison.Ordinal))
                    {
                        if (payload.TryGetProperty("cwd", out JsonElement cwdEl))
                        {
                            string ws = ExtractFolderName(cwdEl.GetString(), workspace);
                            if (!string.IsNullOrEmpty(ws)) workspace = ws;
                        }
                    }
                    else if (string.Equals(rowType, "event_msg", StringComparison.Ordinal))
                    {
                        string? ev = payload.TryGetProperty("type", out JsonElement evEl) ? evEl.GetString() : null;
                        if (string.IsNullOrEmpty(ev)) continue;

                        if (ev == "task_started")
                        {
                            turnCompleted = false;
                            turnAborted = false;
                            lastEventType = ev;
                            if (payload.TryGetProperty("started_at", out JsonElement stEl) && stEl.TryGetInt64(out long unix))
                            {
                                startedAt = DateTimeOffset.FromUnixTimeSeconds(unix).ToLocalTime();
                            }
                        }
                        else if (ev == "task_complete")
                        {
                            turnCompleted = true;
                            turnAborted = false;
                            lastEventType = ev;
                        }
                        else if (ev == "turn_aborted")
                        {
                            turnCompleted = true;
                            turnAborted = true;
                            lastEventType = ev;
                        }
                        else if (ev == "exec_command_begin")
                        {
                            lastEventType = ev;
                            lastToolName = "shell command";
                        }
                        else if (ev == "patch_apply_begin")
                        {
                            lastEventType = ev;
                            lastToolName = "file edits";
                        }
                        else if (ev is "agent_message" or "agent_reasoning")
                        {
                            lastEventType = ev;
                        }
                    }
                }
                catch { }
            }

            if (string.IsNullOrEmpty(sessionId))
            {
                sessionId = Path.GetFileNameWithoutExtension(file.Name);
            }

            AgentRunStatus status;
            string action;
            if (turnCompleted)
            {
                status = AgentRunStatus.Done;
                action = turnAborted ? "Turn interrupted" : "Turn completed";
            }
            else if (age <= ActiveSessionWindow && codexPid > 0)
            {
                status = AgentRunStatus.Working;
                action = !string.IsNullOrEmpty(lastToolName) ? $"Running {lastToolName}" : "Working on turn";
            }
            else if (age <= ActiveSessionWindow && codexPid == 0)
            {
                status = AgentRunStatus.Working;
                action = "Working on turn";
            }
            else if (lastEventType is "exec_command_begin" or "patch_apply_begin" && codexPid > 0 && age <= TimeSpan.FromMinutes(3))
            {
                status = AgentRunStatus.NeedsYou;
                action = $"Waiting in {lastToolName ?? "session"}";
            }
            else
            {
                status = AgentRunStatus.Done;
                action = "Turn idle";
            }

            return new ScannedAgentSession($"codex:{sessionId}", "Codex", action, workspace, status, lastWrite, startedAt, codexPid);
        }
        catch
        {
            return null;
        }
    }

    private static void ScanClaudeSessions(DateTimeOffset now, int claudePid, List<ScannedAgentSession> results)
    {
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "projects");
        if (!Directory.Exists(root)) return;

        foreach (FileInfo file in EnumerateRecentJsonlFiles(root, now - RecentDoneWindow, maxCount: 2))
        {
            ScannedAgentSession? parsed = ParseClaudeSessionFile(file, now, claudePid);
            if (parsed is not null) results.Add(parsed);
        }
    }

    internal static ScannedAgentSession? ParseClaudeSessionFile(FileInfo file, DateTimeOffset now, int claudePid)
    {
        try
        {
            DateTimeOffset lastWrite = new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero).ToLocalTime();
            TimeSpan age = now - lastWrite;
            if (age > RecentDoneWindow) return null;

            string workspace = ExtractFolderName(file.Directory?.Name, "local");
            if (workspace.StartsWith("C--", StringComparison.OrdinalIgnoreCase))
            {
                string trimmed = workspace[3..].Trim('-');
                if (!string.IsNullOrEmpty(trimmed)) workspace = trimmed.Split('-', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? workspace;
            }

            string? stopReason = null;
            string? msgType = null;
            foreach (string line in ReadHeadAndTailLines(file.FullName, headLines: 2, tailBytes: 24576))
            {
                if (string.IsNullOrWhiteSpace(line) || !line.TrimStart().StartsWith('{')) continue;
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(line);
                    JsonElement root = doc.RootElement;
                    if (root.TryGetProperty("cwd", out JsonElement cwdEl))
                    {
                        workspace = ExtractFolderName(cwdEl.GetString(), workspace);
                    }
                    if (root.TryGetProperty("type", out JsonElement tEl)) msgType = tEl.GetString();
                    if (root.TryGetProperty("message", out JsonElement mEl) &&
                        mEl.ValueKind == JsonValueKind.Object &&
                        mEl.TryGetProperty("stop_reason", out JsonElement srEl))
                    {
                        stopReason = srEl.ValueKind == JsonValueKind.Null ? null : srEl.GetString();
                    }
                }
                catch { }
            }

            AgentRunStatus status;
            string action;
            bool finished = string.Equals(stopReason, "end_turn", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(stopReason, "stop_sequence", StringComparison.OrdinalIgnoreCase);

            if (finished)
            {
                status = AgentRunStatus.Done;
                action = "Turn completed";
            }
            else if (age <= ActiveSessionWindow)
            {
                status = AgentRunStatus.Working;
                action = msgType == "user" ? "Thinking..." : "Active CLI turn";
            }
            else if (string.Equals(stopReason, "tool_use", StringComparison.OrdinalIgnoreCase) && claudePid > 0 && age <= TimeSpan.FromMinutes(3))
            {
                status = AgentRunStatus.NeedsYou;
                action = "Waiting for tool approval";
            }
            else
            {
                status = AgentRunStatus.Done;
                action = "Session idle";
            }

            string id = $"claude:{Path.GetFileNameWithoutExtension(file.Name)}";
            return new ScannedAgentSession(id, "Claude Code", action, workspace, status, lastWrite, lastWrite, claudePid);
        }
        catch
        {
            return null;
        }
    }

    private static void ScanAntigravitySessions(DateTimeOffset now, int agyPid, List<ScannedAgentSession> results)
    {
        string brainDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity", "brain");
        if (!Directory.Exists(brainDir)) return;

        try
        {
            var transcripts = new List<FileInfo>();
            foreach (string convDir in Directory.EnumerateDirectories(brainDir))
            {
                string logPath = Path.Combine(convDir, ".system_generated", "logs", "transcript.jsonl");
                if (!File.Exists(logPath)) continue;
                var fi = new FileInfo(logPath);
                DateTimeOffset writeTime = new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero).ToLocalTime();
                if (now - writeTime <= RecentDoneWindow)
                {
                    transcripts.Add(fi);
                }
            }

            foreach (FileInfo fi in transcripts.OrderByDescending(f => f.LastWriteTimeUtc).Take(2))
            {
                ScannedAgentSession? parsed = ParseAntigravityTranscript(fi, now, agyPid);
                if (parsed is not null) results.Add(parsed);
            }
        }
        catch { }
    }

    internal static ScannedAgentSession? ParseAntigravityTranscript(FileInfo file, DateTimeOffset now, int agyPid)
    {
        try
        {
            DateTimeOffset lastWrite = new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero).ToLocalTime();
            TimeSpan age = now - lastWrite;
            if (age > RecentDoneWindow) return null;

            string convId = file.Directory?.Parent?.Parent?.Name ?? "session";
            string? lastType = null;
            string? lastStatus = null;
            bool lastHasToolCalls = false;
            bool lastHasContent = false;
            bool hasWaitingUser = false;

            foreach (string line in ReadHeadAndTailLines(file.FullName, headLines: 0, tailBytes: 32768))
            {
                if (string.IsNullOrWhiteSpace(line) || !line.TrimStart().StartsWith('{')) continue;
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(line);
                    JsonElement root = doc.RootElement;
                    string? rowType = root.TryGetProperty("type", out JsonElement tEl) ? tEl.GetString() : null;
                    string? rowStatus = root.TryGetProperty("status", out JsonElement sEl) ? sEl.GetString() : null;
                    if (!string.IsNullOrEmpty(rowType)) lastType = rowType;
                    if (!string.IsNullOrEmpty(rowStatus)) lastStatus = rowStatus;

                    if (string.Equals(rowType, "PLANNER_RESPONSE", StringComparison.Ordinal))
                    {
                        lastHasToolCalls = root.TryGetProperty("tool_calls", out JsonElement tcEl) &&
                                           tcEl.ValueKind == JsonValueKind.Array &&
                                           tcEl.GetArrayLength() > 0;
                        lastHasContent = root.TryGetProperty("content", out JsonElement cEl) &&
                                         cEl.ValueKind == JsonValueKind.String &&
                                         !string.IsNullOrWhiteSpace(cEl.GetString());
                    }
                    else
                    {
                        lastHasToolCalls = false;
                        lastHasContent = false;
                    }

                    hasWaitingUser = string.Equals(rowStatus, "WAITING", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(rowStatus, "PENDING", StringComparison.OrdinalIgnoreCase);
                }
                catch { }
            }

            AgentRunStatus status;
            string action;
            bool finalPlannerDone =
                string.Equals(lastType, "PLANNER_RESPONSE", StringComparison.Ordinal) &&
                string.Equals(lastStatus, "DONE", StringComparison.OrdinalIgnoreCase) &&
                !lastHasToolCalls &&
                lastHasContent;

            if (hasWaitingUser)
            {
                status = AgentRunStatus.NeedsYou;
                action = "Waiting for confirmation";
            }
            else if (finalPlannerDone)
            {
                status = AgentRunStatus.Done;
                action = "Turn completed";
            }
            else if (age <= TimeSpan.FromMinutes(4))
            {
                status = AgentRunStatus.Working;
                action = lastHasToolCalls
                    ? "Executing step"
                    : (string.Equals(lastType, "GENERIC", StringComparison.Ordinal) ? "Running tools" : "Working on task");
            }
            else
            {
                status = AgentRunStatus.Done;
                action = "Session idle";
            }

            return new ScannedAgentSession($"local:agy-{convId}", "Antigravity", action, "workspace", status, lastWrite, lastWrite, agyPid);
        }
        catch
        {
            return null;
        }
    }

    private static IEnumerable<FileInfo> EnumerateRecentJsonlFiles(string root, DateTimeOffset minWriteTime, int maxCount)
    {
        var matches = new List<FileInfo>();
        try
        {
            var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
            foreach (string path in Directory.EnumerateFiles(root, "*.jsonl", opts))
            {
                try
                {
                    var fi = new FileInfo(path);
                    if (new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero) >= minWriteTime)
                    {
                        matches.Add(fi);
                    }
                }
                catch { }
            }
        }
        catch { }

        return matches.OrderByDescending(f => f.LastWriteTimeUtc).Take(maxCount);
    }

    private static IEnumerable<string> ReadHeadAndTailLines(string path, int headLines, int tailBytes)
    {
        var lines = new List<string>();
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: true);

            for (int i = 0; i < headLines; i++)
            {
                string? line = sr.ReadLine();
                if (line is null) break;
                lines.Add(line);
            }

            if (fs.Length > tailBytes)
            {
                fs.Seek(-tailBytes, SeekOrigin.End);
                using var tailReader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
                _ = tailReader.ReadLine(); // discard partial line
                while (tailReader.ReadLine() is string tl)
                {
                    lines.Add(tl);
                }
            }
            else
            {
                while (sr.ReadLine() is string rest)
                {
                    lines.Add(rest);
                }
            }
        }
        catch { }
        return lines;
    }

    private static string ExtractFolderName(string? path, string fallback)
    {
        if (string.IsNullOrWhiteSpace(path)) return fallback;
        string trimmed = path.Trim().TrimEnd('\\', '/');
        string folder = Path.GetFileName(trimmed);
        if (string.IsNullOrWhiteSpace(folder)) return fallback;
        return folder.Length > 24 ? folder[..24] : folder;
    }

    public void FocusAgent(string id)
    {
        AgentStatusItem? target = _agents.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase));
        if (target is null || target.ProcessId <= 0) return;

        try
        {
            using Process p = Process.GetProcessById(target.ProcessId);
            nint hwnd = p.MainWindowHandle;
            if (hwnd != 0)
            {
                ShowWindow(hwnd, SW_RESTORE);
                SetForegroundWindow(hwnd);
            }
        }
        catch { }
    }

    public void DismissAgent(string id)
    {
        AgentStatusItem? target = _agents.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase));
        if (target is not null && target.Status == AgentRunStatus.Done)
        {
            _dismissedVersions[target.Id] = target.UpdatedAt;
        }
        if (_agents.RemoveAll(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase)) > 0)
        {
            PublishState();
        }
    }

    public void ClearDone()
    {
        foreach (AgentStatusItem item in _agents.Where(a => a.Status == AgentRunStatus.Done))
        {
            _dismissedVersions[item.Id] = item.UpdatedAt;
        }
        _agents.RemoveAll(a => a.Status == AgentRunStatus.Done);
        PublishState();
    }

    public void UpsertAgent(string id, string name, string actionText, string workspace, AgentRunStatus status, int processId = 0)
    {
        int idx = _agents.FindIndex(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase));
        AgentRunStatus? prevStatus = idx >= 0 ? _agents[idx].Status : null;
        DateTimeOffset now = DateTimeOffset.Now;
        DateTimeOffset started = idx >= 0 && _agents[idx].Status != AgentRunStatus.Done
            ? _agents[idx].StartedAt
            : now;
        int pid = processId > 0 ? processId : (idx >= 0 ? _agents[idx].ProcessId : 0);
        var item = new AgentStatusItem(id, name, actionText, workspace, status, now, started, pid);

        if (status != AgentRunStatus.Done)
        {
            _dismissedVersions.Remove(id);
        }

        if (idx >= 0) _agents[idx] = item;
        else _agents.Insert(0, item);

        UpdatePollSchedule();
        PublishState();

        if (status == AgentRunStatus.Done && prevStatus != AgentRunStatus.Done)
        {
            EmitAgentCompletedIfFresh(item);
        }
    }

    private void StartListener()
    {
        try
        {
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{_port}/");
            listener.Start();
            _listener = listener;
            _cts = new CancellationTokenSource();
            _ = AcceptLoopAsync(listener, _cts.Token);
        }
        catch (Exception ex)
        {
            AppLog.Write("Start loopback API listener", ex);
        }
    }

    private void StopListener()
    {
        try { _cts?.Cancel(); } catch { }
        _cts?.Dispose();
        _cts = null;

        if (_listener is not null)
        {
            try { _listener.Stop(); } catch { }
            try { _listener.Close(); } catch { }
            _listener = null;
        }
    }

    private async Task AcceptLoopAsync(HttpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch
            {
                break;
            }
            _ = Task.Run(() => HandleRequestAsync(ctx), ct);
        }
    }

    private const int MaxRequestBodyBytes = 65_536;

    private static bool IsTrustedLoopbackRequest(HttpListenerRequest req)
    {
        string? hostHeader = req.Headers["Host"];
        if (!string.IsNullOrWhiteSpace(hostHeader))
        {
            if (!Uri.TryCreate($"http://{hostHeader.Trim()}", UriKind.Absolute, out Uri? hostUri) ||
                !IsLoopbackHostName(hostUri.Host))
            {
                return false;
            }
        }

        string? originHeader = req.Headers["Origin"];
        if (!string.IsNullOrWhiteSpace(originHeader))
        {
            if (!Uri.TryCreate(originHeader.Trim(), UriKind.Absolute, out Uri? originUri) ||
                !IsLoopbackHostName(originUri.Host))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsLoopbackHostName(string host) =>
        string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(host, "::1", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(host, "[::1]", StringComparison.OrdinalIgnoreCase);

    private static async Task<(bool TooLarge, string Body)> ReadBoundedBodyAsync(Stream stream, int maxBytes)
    {
        using var ms = new MemoryStream();
        byte[] buffer = new byte[4096];
        int total = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > maxBytes)
            {
                return (true, string.Empty);
            }
            ms.Write(buffer, 0, read);
        }

        return (false, Encoding.UTF8.GetString(ms.ToArray()));
    }

    private async Task HandleRequestAsync(HttpListenerContext ctx)
    {
        try
        {
            if (!IsTrustedLoopbackRequest(ctx.Request))
            {
                ctx.Response.StatusCode = 403;
                byte[] denied = Encoding.UTF8.GetBytes("{\"error\":\"forbidden\"}");
                ctx.Response.ContentType = "application/json";
                await ctx.Response.OutputStream.WriteAsync(denied).ConfigureAwait(false);
                ctx.Response.Close();
                return;
            }

            string path = (ctx.Request.Url?.AbsolutePath ?? "/").TrimEnd('/');
            string method = ctx.Request.HttpMethod ?? "GET";
            string? sourceHint = ctx.Request.QueryString?["source"];
            (bool tooLarge, string body) = await ReadBoundedBodyAsync(ctx.Request.InputStream, MaxRequestBodyBytes).ConfigureAwait(false);
            if (tooLarge)
            {
                ctx.Response.StatusCode = 413;
                byte[] err = Encoding.UTF8.GetBytes("{\"error\":\"payload_too_large\"}");
                ctx.Response.ContentType = "application/json";
                await ctx.Response.OutputStream.WriteAsync(err).ConfigureAwait(false);
                ctx.Response.Close();
                return;
            }

            if (path.Equals("/notify", StringComparison.OrdinalIgnoreCase))
            {
                string title = "MyNotch";
                string msg = body;
                string app = "API";
                if (!string.IsNullOrWhiteSpace(body) && body.TrimStart().StartsWith('{'))
                {
                    using JsonDocument doc = JsonDocument.Parse(body);
                    JsonElement root = doc.RootElement;
                    if (root.TryGetProperty("title", out JsonElement t)) title = t.GetString() ?? title;
                    if (root.TryGetProperty("body", out JsonElement b)) msg = b.GetString() ?? msg;
                    else if (root.TryGetProperty("message", out JsonElement m)) msg = m.GetString() ?? msg;
                    if (root.TryGetProperty("app", out JsonElement a)) app = a.GetString() ?? app;
                }
                _ = _dispatcher.BeginInvoke(() => CustomNotifyReceived?.Invoke(app, title, msg));
            }
            else if (path.Equals("/agent", StringComparison.OrdinalIgnoreCase) ||
                     path.Equals("/agent/event", StringComparison.OrdinalIgnoreCase) ||
                     path.Equals("/tile", StringComparison.OrdinalIgnoreCase))
            {
                if (method.Equals("GET", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(body))
                {
                    using var ms = new MemoryStream();
                    using (var w = new Utf8JsonWriter(ms))
                    {
                        w.WriteStartObject();
                        w.WriteBoolean("ok", true);
                        w.WriteStartArray("agents");
                        foreach (AgentStatusItem a in Current.Agents)
                        {
                            w.WriteStartObject();
                            w.WriteString("id", a.Id);
                            w.WriteString("name", a.Name);
                            w.WriteString("actionText", a.ActionText);
                            w.WriteString("workspace", a.Workspace);
                            w.WriteNumber("status", (int)a.Status);
                            w.WriteString("updatedAt", a.UpdatedAt);
                            w.WriteString("startedAt", a.StartedAt);
                            w.WriteNumber("processId", a.ProcessId);
                            w.WriteEndObject();
                        }
                        w.WriteEndArray();
                        w.WriteEndObject();
                    }
                    byte[] stateJson = ms.ToArray();
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.OutputStream.WriteAsync(stateJson).ConfigureAwait(false);
                    ctx.Response.Close();
                    return;
                }

                ApplyAgentJsonLine(body, sourceHint);
            }
            else if (path.Equals("/clear", StringComparison.OrdinalIgnoreCase))
            {
                _ = _dispatcher.BeginInvoke(ClearDone);
            }

            byte[] ok = Encoding.UTF8.GetBytes("{\"ok\":true}");
            ctx.Response.ContentType = "application/json";
            await ctx.Response.OutputStream.WriteAsync(ok).ConfigureAwait(false);
            ctx.Response.Close();
        }
        catch (JsonException)
        {
            try
            {
                ctx.Response.StatusCode = 400;
                byte[] err = Encoding.UTF8.GetBytes("{\"error\":\"invalid json\"}");
                ctx.Response.ContentType = "application/json";
                await ctx.Response.OutputStream.WriteAsync(err).ConfigureAwait(false);
                ctx.Response.Close();
            }
            catch { }
        }
        catch
        {
            try { ctx.Response.Abort(); } catch { }
        }
    }

    internal static ParsedAgentEvent? TryParseAgentJsonLine(string body, string? sourceHint = null)
    {
        if (string.IsNullOrWhiteSpace(body) || !body.TrimStart().StartsWith('{')) return null;

        using JsonDocument doc = JsonDocument.Parse(body);
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;

        string? hookEvent = GetStringProp(root, "hook_event_name", "event", "hook");
        string? explicitStatus = GetStringProp(root, "status", "state");
        string? explicitName = GetStringProp(root, "name", "agent", "agent_name");
        string? explicitAction = GetStringProp(root, "action", "detail", "title");

        // Ignore empty/healthcheck payloads that contain no agent identity, hook event, action, or status.
        if (string.IsNullOrWhiteSpace(hookEvent) &&
            string.IsNullOrWhiteSpace(explicitStatus) &&
            string.IsNullOrWhiteSpace(explicitName) &&
            string.IsNullOrWhiteSpace(explicitAction))
        {
            return null;
        }

        string? transcriptPath = GetStringProp(root, "transcript_path");
        string normalizedSource = ResolveAgentSource(sourceHint, explicitName, transcriptPath);
        string name = explicitName ?? FormatSourceDisplayName(normalizedSource);

        string? rawSessionId = GetStringProp(root, "id", "session_id", "thread_id", "conversation_id");
        string id = !string.IsNullOrWhiteSpace(rawSessionId)
            ? (rawSessionId.Contains(':') || string.IsNullOrEmpty(normalizedSource)
                ? rawSessionId
                : $"{normalizedSource}:{rawSessionId}")
            : (!string.IsNullOrEmpty(normalizedSource) ? $"{normalizedSource}:hook" : "agent-1");

        string? cwd = GetStringProp(root, "cwd");
        string workspace = GetStringProp(root, "workspace", "repo")
            ?? ExtractFolderName(cwd, "local");

        int pid = 0;
        if (root.TryGetProperty("pid", out JsonElement pEl) && pEl.TryGetInt32(out int parsedPid)) pid = parsedPid;

        string? toolName = GetStringProp(root, "tool_name");
        AgentRunStatus status;
        string action;

        if (!string.IsNullOrWhiteSpace(explicitStatus))
        {
            status = explicitStatus.Trim().ToLowerInvariant() switch
            {
                "needs_you" or "needsyou" or "waiting" or "permission" or "approval" => AgentRunStatus.NeedsYou,
                "done" or "finished" or "completed" or "stopped" or "idle" or "aborted" or "cancelled" => AgentRunStatus.Done,
                _ => AgentRunStatus.Working
            };
            action = explicitAction ?? (status == AgentRunStatus.Done ? "Turn completed" : status == AgentRunStatus.NeedsYou ? "Needs input" : "Working...");
        }
        else if (!string.IsNullOrWhiteSpace(hookEvent))
        {
            switch (hookEvent.Trim().ToLowerInvariant())
            {
                case "stop":
                case "sessionend":
                case "turncomplete":
                    status = AgentRunStatus.Done;
                    action = explicitAction ?? (hookEvent.Equals("SessionEnd", StringComparison.OrdinalIgnoreCase) ? "Session ended" : "Turn completed");
                    break;
                case "subagentstop":
                    status = AgentRunStatus.Working;
                    action = explicitAction ?? "Subagent wrapped up";
                    break;
                case "interrupt":
                case "turnaborted":
                    status = AgentRunStatus.Done;
                    action = explicitAction ?? "Interrupted";
                    break;
                case "permissionrequest":
                    status = AgentRunStatus.NeedsYou;
                    action = explicitAction ?? (!string.IsNullOrEmpty(toolName) ? $"Approve {toolName}" : "Needs approval");
                    break;
                case "notification":
                    string? notifType = GetStringProp(root, "notification_type");
                    status = notifType is "permission_prompt" or "idle_prompt" or "elicitation_dialog"
                        ? AgentRunStatus.NeedsYou
                        : AgentRunStatus.NeedsYou;
                    action = explicitAction ?? GetStringProp(root, "message") ?? "Needs attention";
                    break;
                case "userpromptsubmit":
                    status = AgentRunStatus.Working;
                    action = explicitAction ?? "Thinking...";
                    break;
                case "pretooluse":
                    status = AgentRunStatus.Working;
                    action = explicitAction ?? (!string.IsNullOrEmpty(toolName) ? $"Running {toolName}" : "Running tool");
                    break;
                case "posttooluse":
                case "posttoolusefailure":
                    status = AgentRunStatus.Working;
                    action = explicitAction ?? (!string.IsNullOrEmpty(toolName) ? $"Finished {toolName}" : "Continuing turn");
                    break;
                default:
                    status = AgentRunStatus.Working;
                    action = explicitAction ?? hookEvent;
                    break;
            }
        }
        else
        {
            status = AgentRunStatus.Working;
            action = explicitAction ?? "Working...";
        }

        return new ParsedAgentEvent(id, name, action, workspace, status, pid);
    }

    private void ApplyAgentJsonLine(string body, string? sourceHint = null)
    {
        ParsedAgentEvent? parsed = TryParseAgentJsonLine(body, sourceHint);
        if (parsed is null) return;

        _ = _dispatcher.BeginInvoke(() =>
            UpsertAgent(parsed.Id, parsed.Name, parsed.Action, parsed.Workspace, parsed.Status, parsed.Pid));
    }

    private static string? GetStringProp(JsonElement root, params string[] names)
    {
        foreach (string n in names)
        {
            if (root.TryGetProperty(n, out JsonElement el) && el.ValueKind == JsonValueKind.String)
            {
                string? val = el.GetString();
                if (!string.IsNullOrWhiteSpace(val)) return val.Trim();
            }
        }
        return null;
    }

    private static string ResolveAgentSource(string? sourceHint, string? explicitName, string? transcriptPath)
    {
        string combined = (sourceHint ?? string.Empty).Trim().ToLowerInvariant();
        if (combined.Contains("codex", StringComparison.Ordinal)) return "codex";
        if (combined.Contains("claude", StringComparison.Ordinal)) return "claude";
        if (combined.Contains("antigravity", StringComparison.Ordinal)) return "antigravity";
        if (combined.Contains("cursor", StringComparison.Ordinal)) return "cursor";
        if (combined.Contains("gemini", StringComparison.Ordinal)) return "gemini";

        string nameLow = (explicitName ?? string.Empty).Trim().ToLowerInvariant();
        if (nameLow.Contains("codex", StringComparison.Ordinal)) return "codex";
        if (nameLow.Contains("claude", StringComparison.Ordinal)) return "claude";
        if (nameLow.Contains("antigravity", StringComparison.Ordinal)) return "antigravity";
        if (nameLow.Contains("cursor", StringComparison.Ordinal)) return "cursor";

        string tp = (transcriptPath ?? string.Empty).ToLowerInvariant();
        if (tp.Contains(".codex", StringComparison.Ordinal)) return "codex";
        if (tp.Contains(".claude", StringComparison.Ordinal)) return "claude";
        if (tp.Contains("antigravity", StringComparison.Ordinal)) return "antigravity";

        return combined;
    }

    private static string FormatSourceDisplayName(string normalizedSource) => normalizedSource switch
    {
        "codex" => "Codex",
        "claude" => "Claude Code",
        "antigravity" => "Antigravity",
        "cursor" => "Cursor",
        "gemini" => "Gemini CLI",
        _ => "Coding Agent"
    };

    internal sealed record ScannedAgentSession(
        string Id,
        string Name,
        string ActionText,
        string Workspace,
        AgentRunStatus Status,
        DateTimeOffset UpdatedAt,
        DateTimeOffset StartedAt,
        int ProcessId);

    internal sealed record ParsedAgentEvent(
        string Id,
        string Name,
        string Action,
        string Workspace,
        AgentRunStatus Status,
        int Pid);

    private readonly object _eventsReadLock = new();

    private void StartEventsWatcher()
    {
        try
        {
            string? dir = Path.GetDirectoryName(EventsFilePath);
            if (string.IsNullOrEmpty(dir)) return;
            Directory.CreateDirectory(dir);
            if (File.Exists(EventsFilePath))
            {
                _eventsFileOffset = new FileInfo(EventsFilePath).Length;
            }

            _eventsWatcher = new FileSystemWatcher(dir, Path.GetFileName(EventsFilePath))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime
            };
            _eventsWatcher.Changed += (_, _) => ReadNewAgentEvents();
            _eventsWatcher.Created += (_, _) => { lock (_eventsReadLock) { _eventsFileOffset = 0; } ReadNewAgentEvents(); };
            _eventsWatcher.Error += (_, _) => { };
            _eventsWatcher.EnableRaisingEvents = !_disposed && _enabled;
        }
        catch { }
    }

    private void ReadNewAgentEvents()
    {
        if (_disposed) return;
        lock (_eventsReadLock)
        {
            if (_disposed) return;
            try
            {
                if (!File.Exists(EventsFilePath)) return;
                using var fs = new FileStream(EventsFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (fs.Length < _eventsFileOffset) _eventsFileOffset = 0;
                fs.Position = _eventsFileOffset;
                using var sr = new StreamReader(fs, Encoding.UTF8);
                while (sr.ReadLine() is string line)
                {
                    try { ApplyAgentJsonLine(line); } catch { }
                }
                _eventsFileOffset = fs.Position;
            }
            catch { }
        }
    }

    private void PublishState()
    {
        var ordered = _agents
            .OrderBy(a => a.Status)
            .ThenByDescending(a => a.UpdatedAt)
            .ToArray();
        Current = new AgentsState(ordered);
        StateChanged?.Invoke(Current);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pollTimer.Stop();
        _eventsWatcher?.Dispose();
        _eventsWatcher = null;
        StopListener();
    }

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hWnd, int nCmdShow);
}
