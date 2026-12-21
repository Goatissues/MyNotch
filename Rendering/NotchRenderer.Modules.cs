using MyNotch.Models;
using SkiaSharp;

namespace MyNotch.Rendering;

public sealed partial class NotchRenderer
{
    private static readonly SKPathEffect s_dashedSlotEffect = SKPathEffect.CreateDash(new[] { 4.5f, 3.5f }, 0f);

    private void DrawDashedRoundedRect(SKCanvas canvas, SKRect rect, float radius, SKColor fillColor, SKColor strokeColor)
    {
        _chipBgPaint.Color = fillColor;
        canvas.DrawRoundRect(rect, radius, radius, _chipBgPaint);

        _strokePaint.Color = strokeColor;
        _strokePaint.StrokeWidth = 1.15f;
        _strokePaint.PathEffect = s_dashedSlotEffect;
        canvas.DrawRoundRect(rect, radius, radius, _strokePaint);
        _strokePaint.PathEffect = null;
    }

    private NotchHitLayout BuildModuleHitLayout(
        bool isInteractive,
        SKRect tabMusic,
        SKRect tabControls,
        SKRect tabNotifications,
        SKRect tabWidgets,
        SKRect paletteToggle,
        SKRect openSettings,
        IReadOnlyList<NotchDynamicHit> dynamicHits) =>
        new(
            IsInteractive: isInteractive,
            TabMusic: tabMusic,
            TabControls: tabControls,
            TabNotifications: tabNotifications,
            TabStatus: tabWidgets,
            LyricsToggle: default,
            PaletteToggle: paletteToggle,
            OpenSettings: openSettings,
            QuickToggleMode: default,
            PreviousButton: default, PlayPauseButton: default, NextButton: default, ProgressTrack: default, ProgressHitBox: default,
            VolumeMuteButton: default, VolumeTrack: default, VolumeHitBox: default, BrightnessTrack: default, BrightnessHitBox: default,
            OutputDeviceButton: default, WifiButton: default, BluetoothButton: default, DndButton: default, PowerModeButton: default,
            QuickRemind5mButton: default, QuickRemind15mButton: default, QuickRemind30mButton: default, ClearAllButton: default,
            DynamicHits: dynamicHits);

    // =========================================================================
    // 1. WEB DRAWER TAB (3 x 2 horizontal pill grid, matching web.webp)
    // =========================================================================
    private NotchHitLayout DrawWebTab(
        SKCanvas canvas,
        SKRect body,
        NotchRenderFrame frame,
        float alphaFactor,
        bool isInteractive,
        SKRect tabMusic,
        SKRect tabControls,
        SKRect tabNotifications,
        SKRect tabWidgets,
        SKRect paletteToggle,
        SKRect openSettings,
        List<NotchDynamicHit> dynamicHits)
    {
        bool isLight = NotchThemes.IsLightTheme(frame.BackgroundColor);
        byte a = (byte)(frame.TextColor.Alpha * alphaFactor);
        byte subA = (byte)(155 * alphaFactor);
        IReadOnlyList<WebBookmarkConfig> sites = frame.WebBookmarks ?? Array.Empty<WebBookmarkConfig>();

        const int cols = 3;
        const float gapX = 8f;
        const float gapY = 8f;
        float footerH = 18f;
        float gridH = MathF.Max(68f, body.Height - footerH - 8f);
        float cardH = MathF.Min(54f, (gridH - gapY) / 2f);
        float cardW = (body.Width - gapX * (cols - 1)) / cols;
        int showCount = Math.Min(sites.Count, 5); // up to 5 sites + 1 '+ Add a site' slot in 3x2 grid

        for (int i = 0; i < showCount; i++)
        {
            int col = i % cols;
            int row = i / cols;
            WebBookmarkConfig site = sites[i];
            var card = new SKRect(
                body.Left + col * (cardW + gapX),
                body.Top + row * (cardH + gapY),
                body.Left + col * (cardW + gapX) + cardW,
                body.Top + row * (cardH + gapY) + cardH);

            bool hovered = frame.HoveredControl == NotchControlId.OpenWebSite && frame.HoveredIndex == i;
            dynamicHits.Add(new NotchDynamicHit(card, NotchControlId.OpenWebSite, Index: i, Url: site.Url));

            SKColor siteAccent = NotchConfig.ParseColor(site.AccentHex, frame.AccentColor);
            DrawGlassCard(canvas, card, 13f, isLight, alphaFactor * (hovered ? 1.18f : 1f));

            // Subtle NotchPixel horizontal accent wash across the left side of the pill card
            canvas.Save();
            _clipPath.Reset();
            _clipPath.AddRoundRect(card, 13f, 13f);
            canvas.ClipPath(_clipPath, SKClipOperation.Intersect, antialias: true);
            using (var wash = SKShader.CreateLinearGradient(
                new SKPoint(card.Left, card.MidY),
                new SKPoint(card.Right, card.MidY),
                new[] { siteAccent.WithAlpha((byte)((hovered ? 68 : 42) * alphaFactor)), siteAccent.WithAlpha((byte)(8 * alphaFactor)) },
                new[] { 0f, 1f },
                SKShaderTileMode.Clamp))
            {
                _shaderPaint.Shader = wash;
                canvas.DrawRect(card, _shaderPaint);
                _shaderPaint.Shader = null;
            }
            canvas.Restore();

            float badgeSz = Math.Clamp(cardH * 0.52f, 24f, 28f);
            var badge = new SKRect(card.Left + 10f, card.MidY - badgeSz / 2f, card.Left + 10f + badgeSz, card.MidY + badgeSz / 2f);
            string host = Uri.TryCreate(site.Url, UriKind.Absolute, out Uri? u)
                ? u.Host.Replace("www.", "", StringComparison.OrdinalIgnoreCase).ToLowerInvariant()
                : site.Url.ToLowerInvariant();
            DrawWebSiteBadge(canvas, badge, site, host, siteAccent, frame.WebIcons, alphaFactor);

            float textL = badge.Right + 9f;
            float maxW = MathF.Max(20f, card.Right - textL - 8f);
            _textPaint.Color = frame.TextColor.WithAlpha(a);
            canvas.DrawText(FitTextWithEllipsis(site.Title, _smallMediumFont, maxW), textL, card.MidY - 2f, SKTextAlign.Left, _smallMediumFont, _textPaint);

            _textPaint.Color = frame.TextColor.WithAlpha(subA);
            canvas.DrawText(FitTextWithEllipsis(ToDisplaySiteHost(host), _smallFont, maxW), textL, card.MidY + 12f, SKTextAlign.Left, _smallFont, _textPaint);

            if (frame.OpenWebHosts is not null && frame.OpenWebHosts.Contains(host))
            {
                _chipBorderPaint.Color = siteAccent.WithAlpha((byte)(135 * alphaFactor));
                canvas.DrawRoundRect(card, 13f, 13f, _chipBorderPaint);
                var dockBar = new SKRect(card.MidX - 8f, card.Bottom - 4f, card.MidX + 8f, card.Bottom - 2f);
                _dotPaint.Color = siteAccent.WithAlpha((byte)(230 * alphaFactor));
                canvas.DrawRoundRect(dockBar, 1f, 1f, _dotPaint);
            }
        }

        // "+ Add a site" dashed cell in the next grid slot
        int addIdx = showCount;
        int addCol = addIdx % cols;
        int addRow = addIdx / cols;
        var addCard = new SKRect(
            body.Left + addCol * (cardW + gapX),
            body.Top + addRow * (cardH + gapY),
            body.Left + addCol * (cardW + gapX) + cardW,
            body.Top + addRow * (cardH + gapY) + cardH);
        dynamicHits.Add(new NotchDynamicHit(addCard, NotchControlId.AddWebSite));

        bool addHovered = frame.HoveredControl == NotchControlId.AddWebSite;
        DrawDashedRoundedRect(
            canvas, addCard, 13f,
            (isLight ? SKColors.Black : SKColors.White).WithAlpha((byte)((addHovered ? 24 : 10) * alphaFactor)),
            (isLight ? SKColors.Black : SKColors.White).WithAlpha((byte)((addHovered ? 120 : 58) * alphaFactor)));

        _textPaint.Color = frame.TextColor.WithAlpha((byte)((addHovered ? 245 : 185) * alphaFactor));
        canvas.DrawText("+  Add a site", addCard.MidX, addCard.MidY + 3.8f, SKTextAlign.Center, _smallMediumFont, _textPaint);

        _textPaint.Color = frame.TextColor.WithAlpha((byte)(145 * alphaFactor));
        canvas.DrawText("Add a site: any page, signed in, one click away.", body.Left + 2f, body.Bottom - 2f, SKTextAlign.Left, _smallFont, _textPaint);

        return BuildModuleHitLayout(isInteractive, tabMusic, tabControls, tabNotifications, tabWidgets, paletteToggle, openSettings, dynamicHits);
    }

    private static readonly string[] SiteLabelPrefixes = { "www.", "mobile.", "m.", "music.", "open.", "en." };

    private static string ToDisplaySiteHost(string host)
    {
        string label = host;
        bool stripped = true;
        while (stripped)
        {
            stripped = false;
            foreach (string prefix in SiteLabelPrefixes)
            {
                if (label.Length > prefix.Length + 3 &&
                    label.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                    label.IndexOf('.', prefix.Length) > prefix.Length)
                {
                    label = label[prefix.Length..];
                    stripped = true;
                    break;
                }
            }
        }

        return label;
    }

    private void DrawWebSiteBadge(
        SKCanvas canvas,
        SKRect badge,
        WebBookmarkConfig site,
        string host,
        SKColor siteAccent,
        IReadOnlyDictionary<string, SKImage>? webIcons,
        float alphaFactor)
    {
        // 1. Crisp built-in brand logos matching NotchPixel's web.webp
        if (host.Contains("music.youtube", StringComparison.Ordinal))
        {
            _dotPaint.Color = new SKColor(255, 0, 51, (byte)(248 * alphaFactor));
            canvas.DrawCircle(badge.MidX, badge.MidY, badge.Width * 0.48f, _dotPaint);

            _strokePaint.Color = SKColors.White.WithAlpha((byte)(235 * alphaFactor));
            _strokePaint.StrokeWidth = 1.45f;
            canvas.DrawCircle(badge.MidX, badge.MidY, badge.Width * 0.28f, _strokePaint);

            _iconPath.Reset();
            float pr = badge.Width * 0.14f;
            _iconPath.MoveTo(badge.MidX - pr * 0.55f, badge.MidY - pr);
            _iconPath.LineTo(badge.MidX + pr * 1.1f, badge.MidY);
            _iconPath.LineTo(badge.MidX - pr * 0.55f, badge.MidY + pr);
            _iconPath.Close();
            _iconPaint.Color = SKColors.White.WithAlpha((byte)(252 * alphaFactor));
            canvas.DrawPath(_iconPath, _iconPaint);
            return;
        }

        if (host.Contains("youtube.com", StringComparison.Ordinal) || host.Contains("youtu.be", StringComparison.Ordinal))
        {
            var ytRect = new SKRect(badge.Left + 1f, badge.MidY - badge.Height * 0.35f, badge.Right - 1f, badge.MidY + badge.Height * 0.35f);
            _dotPaint.Color = new SKColor(255, 0, 0, (byte)(248 * alphaFactor));
            canvas.DrawRoundRect(ytRect, 6f, 6f, _dotPaint);

            _iconPath.Reset();
            float pr = badge.Width * 0.16f;
            _iconPath.MoveTo(badge.MidX - pr * 0.6f, badge.MidY - pr);
            _iconPath.LineTo(badge.MidX + pr * 1.15f, badge.MidY);
            _iconPath.LineTo(badge.MidX - pr * 0.6f, badge.MidY + pr);
            _iconPath.Close();
            _iconPaint.Color = SKColors.White.WithAlpha((byte)(252 * alphaFactor));
            canvas.DrawPath(_iconPath, _iconPaint);
            return;
        }

        if (host.Contains("spotify.com", StringComparison.Ordinal))
        {
            _dotPaint.Color = new SKColor(30, 215, 96, (byte)(248 * alphaFactor));
            canvas.DrawCircle(badge.MidX, badge.MidY, badge.Width * 0.48f, _dotPaint);

            _strokePaint.Color = new SKColor(12, 14, 16, (byte)(245 * alphaFactor));
            _strokePaint.StrokeCap = SKStrokeCap.Round;
            for (int arcIdx = 0; arcIdx < 3; arcIdx++)
            {
                float yOff = (arcIdx - 1) * 3.1f + 0.5f;
                float halfSpan = 6.2f - arcIdx * 1.15f;
                float arch = 2.0f - arcIdx * 0.3f;
                _strokePaint.StrokeWidth = 1.85f - arcIdx * 0.2f;
                _iconPath.Reset();
                _iconPath.MoveTo(badge.MidX - halfSpan, badge.MidY + yOff);
                _iconPath.QuadTo(badge.MidX, badge.MidY + yOff - arch, badge.MidX + halfSpan, badge.MidY + yOff);
                canvas.DrawPath(_iconPath, _strokePaint);
            }
            return;
        }

        if (host.Contains("wikipedia.org", StringComparison.Ordinal))
        {
            _dotPaint.Color = new SKColor(72, 82, 99, (byte)(238 * alphaFactor));
            canvas.DrawRoundRect(badge, 8f, 8f, _dotPaint);

            _strokePaint.Color = SKColors.White.WithAlpha((byte)(248 * alphaFactor));
            _strokePaint.StrokeWidth = 1.55f;
            _strokePaint.StrokeCap = SKStrokeCap.Round;
            _strokePaint.StrokeJoin = SKStrokeJoin.Round;
            float l = badge.MidX - 6.5f;
            float t = badge.MidY - 4.8f;
            float b = badge.MidY + 4.8f;
            _iconPath.Reset();
            _iconPath.MoveTo(l, t);
            _iconPath.LineTo(l + 3.2f, b);
            _iconPath.LineTo(badge.MidX, t + 1.2f);
            _iconPath.LineTo(badge.MidX + 3.3f, b);
            _iconPath.LineTo(l + 13.0f, t);
            canvas.DrawPath(_iconPath, _strokePaint);
            return;
        }

        // 2. Real cached website favicon (for user-added custom sites like Claude, ChatGPT, GitHub)
        if (webIcons is not null && webIcons.TryGetValue(host, out SKImage? favicon) && favicon is { Handle: not 0 })
        {
            _dotPaint.Color = new SKColor(28, 31, 40, (byte)(230 * alphaFactor));
            canvas.DrawRoundRect(badge, 8f, 8f, _dotPaint);

            var imgRect = new SKRect(badge.Left + 4f, badge.Top + 4f, badge.Right - 4f, badge.Bottom - 4f);
            canvas.Save();
            _clipPath.Reset();
            _clipPath.AddRoundRect(imgRect, 5f, 5f);
            canvas.ClipPath(_clipPath, SKClipOperation.Intersect, antialias: true);
            _imagePaint.Color = SKColors.White.WithAlpha((byte)(252 * alphaFactor));
            canvas.DrawImage(favicon, imgRect, LinearSampling, _imagePaint);
            _imagePaint.Color = SKColors.White;
            canvas.Restore();
            return;
        }

        // 3. Monogram fallback while favicon loads or offline
        _dotPaint.Color = siteAccent.WithAlpha((byte)(238 * alphaFactor));
        canvas.DrawRoundRect(badge, 8f, 8f, _dotPaint);

        string letter = string.IsNullOrWhiteSpace(site.Title) ? "W" : site.Title.Trim()[0].ToString().ToUpperInvariant();
        _textPaint.Color = SKColors.White.WithAlpha((byte)(250 * alphaFactor));
        canvas.DrawText(letter, badge.MidX, badge.MidY + 4.2f, SKTextAlign.Center, _compactFont, _textPaint);
    }

    // =========================================================================
    // 2. AI AGENTS TAB (agents.mp4 proportions + status bar + 3 rows)
    // =========================================================================
    private NotchHitLayout DrawAgentsTab(
        SKCanvas canvas,
        SKRect body,
        NotchRenderFrame frame,
        float alphaFactor,
        bool isInteractive,
        SKRect tabMusic,
        SKRect tabControls,
        SKRect tabNotifications,
        SKRect tabWidgets,
        SKRect paletteToggle,
        SKRect openSettings,
        List<NotchDynamicHit> dynamicHits)
    {
        bool isLight = NotchThemes.IsLightTheme(frame.BackgroundColor);
        byte a = (byte)(frame.TextColor.Alpha * alphaFactor);
        byte subA = (byte)(198 * alphaFactor);
        AgentsState st = frame.Agents;

        // Top summary row: single recessed segmented strip instead of 3 standalone pills
        float headerH = 22f;
        bool fNeeds = frame.AgentStatusFilter == AgentRunStatus.NeedsYou;
        bool fWork = frame.AgentStatusFilter == AgentRunStatus.Working;
        bool fDone = frame.AgentStatusFilter == AgentRunStatus.Done;

        string lblNeeds = $"{st.NeedsYouCount} needs";
        string lblWork = $"{st.WorkingCount} working";
        string lblDone = $"{st.DoneCount} done";
        float wNeeds = _smallMediumFont.MeasureText(lblNeeds) + 21f;
        float wWork = _smallMediumFont.MeasureText(lblWork) + 21f;
        float wDone = _smallMediumFont.MeasureText(lblDone) + 21f;
        float stripPad = 2f;
        float stripW = wNeeds + wWork + wDone + stripPad * 2f;
        var stripRect = new SKRect(body.Left, body.Top, body.Left + stripW, body.Top + headerH);

        float savedHeaderBorderW = _chipBorderPaint.StrokeWidth;
        SKColor baseTone = isLight ? SKColors.Black : SKColors.White;
        _chipBgPaint.Color = baseTone.WithAlpha((byte)(13 * alphaFactor));
        _chipBorderPaint.Color = baseTone.WithAlpha((byte)(20 * alphaFactor));
        _chipBorderPaint.StrokeWidth = 0.75f;
        canvas.DrawRoundRect(stripRect, headerH * 0.5f, headerH * 0.5f, _chipBgPaint);
        canvas.DrawRoundRect(stripRect, headerH * 0.5f, headerH * 0.5f, _chipBorderPaint);
        _chipBorderPaint.StrokeWidth = savedHeaderBorderW;

        float x = stripRect.Left + stripPad;
        float segH = headerH - stripPad * 2f;
        float segTop = stripRect.Top + stripPad;
        x += DrawAgentFilterPill(canvas, x, segTop, segH, new SKColor(255, 159, 10), new SKColor(255, 179, 64),
            lblNeeds, NotchControlId.AgentFilterNeedsYou, fNeeds, st.NeedsYouCount > 0,
            frame.HoveredControl == NotchControlId.AgentFilterNeedsYou, frame.TextColor, isLight, alphaFactor, dynamicHits);
        x += DrawAgentFilterPill(canvas, x, segTop, segH, new SKColor(10, 132, 255), new SKColor(90, 200, 250),
            lblWork, NotchControlId.AgentFilterWorking, fWork, st.WorkingCount > 0,
            frame.HoveredControl == NotchControlId.AgentFilterWorking, frame.TextColor, isLight, alphaFactor, dynamicHits);
        x += DrawAgentFilterPill(canvas, x, segTop, segH, new SKColor(48, 209, 88), new SKColor(102, 224, 132),
            lblDone, NotchControlId.AgentFilterDone, fDone, st.DoneCount > 0,
            frame.HoveredControl == NotchControlId.AgentFilterDone, frame.TextColor, isLight, alphaFactor, dynamicHits);
        x = stripRect.Right + 9f;

        IReadOnlyList<AgentStatusItem> filtered = frame.AgentStatusFilter is AgentRunStatus filterStatus
            ? st.Agents.Where(ag => ag.Status == filterStatus).ToArray()
            : st.Agents;

        int maxRows = 3;
        int maxScroll = Math.Max(0, filtered.Count - maxRows);
        int startIdx = Math.Clamp(frame.AgentScrollOffset, 0, maxScroll);
        int endIdx = Math.Min(filtered.Count, startIdx + maxRows);

        if (filtered.Count > 0)
        {
            _textPaint.Color = (isLight ? frame.TextColor : new SKColor(235, 235, 245)).WithAlpha((byte)(120 * alphaFactor));
            canvas.DrawText($"{startIdx + 1}-{endIdx} of {filtered.Count}", x, body.Top + 14.5f, SKTextAlign.Left, _smallMediumFont, _textPaint);
        }

        var clearBtn = new SKRect(body.Right - 42f, body.Top, body.Right, body.Top + headerH);
        dynamicHits.Add(new NotchDynamicHit(clearBtn, NotchControlId.ClearAgents));
        _textPaint.Color = (isLight ? frame.TextColor : new SKColor(235, 235, 245)).WithAlpha((byte)((frame.HoveredControl == NotchControlId.ClearAgents ? 240 : 145) * alphaFactor));
        canvas.DrawText("Clear", clearBtn.Right, body.Top + 14.5f, SKTextAlign.Right, _smallMediumFont, _textPaint);

        float listTop = body.Top + headerH + 8f;
        if (filtered.Count == 0)
        {
            var empty = new SKRect(body.Left, listTop, body.Right, body.Bottom);
            DrawGlassCard(canvas, empty, 13f, isLight, alphaFactor);

            var icoBox = new SKRect(empty.Left + 16f, empty.MidY - 22f, empty.Left + 52f, empty.MidY + 14f);
            _chipBgPaint.Color = (isLight ? SKColors.Black : SKColors.White).WithAlpha((byte)(20 * alphaFactor));
            canvas.DrawRoundRect(icoBox, 10f, 10f, _chipBgPaint);
            DrawLucideIcon(canvas, Lucide.Terminal, icoBox.MidX, icoBox.MidY, 17f, frame.TextColor.WithAlpha((byte)(200 * alphaFactor)), 1.75f);

            float textLeft = icoBox.Right + 13f;
            _textPaint.Color = frame.TextColor.WithAlpha(a);
            canvas.DrawText(frame.AgentStatusFilter is null ? "No active coding agents" : "No agents match filter",
                textLeft, icoBox.MidY - 1f, SKTextAlign.Left, _notifTitleFont, _textPaint);
            _textPaint.Color = frame.TextColor.WithAlpha(subA);
            DrawTextWithFallback(canvas,
                FitTextWithEllipsis("Detects Claude Code, Codex, Antigravity, Cursor or localhost:47823/agent", _smallFont, empty.Right - textLeft - 14f),
                textLeft, icoBox.MidY + 15f, SKTextAlign.Left, _smallFont, _textPaint);

            var copyHookBtn = new SKRect(empty.Left + 16f, empty.Bottom - 28f, empty.Left + 108f, empty.Bottom - 8f);
            dynamicHits.Add(new NotchDynamicHit(copyHookBtn, NotchControlId.CopyAgentHook));
            bool hoverHook = frame.HoveredControl == NotchControlId.CopyAgentHook;
            _dotPaint.Color = (isLight ? frame.TextColor : SKColors.White).WithAlpha((byte)((hoverHook ? 255 : 235) * alphaFactor));
            canvas.DrawRoundRect(copyHookBtn, 10f, 10f, _dotPaint);
            _textPaint.Color = (isLight ? SKColors.White : new SKColor(18, 19, 24)).WithAlpha((byte)(248 * alphaFactor));
            canvas.DrawText(frame.CopiedAgentHook ? "Copied hook \u2713" : "Copy hook", copyHookBtn.MidX, copyHookBtn.MidY + 3.5f, SKTextAlign.Center, _smallMediumFont, _textPaint);
        }
        else
        {
            const float gap = 6f;
            float rowH = MathF.Min(44f, (body.Bottom - listTop - gap * (maxRows - 1)) / maxRows);
            for (int slot = 0; slot < (endIdx - startIdx); slot++)
            {
                AgentStatusItem ag = filtered[startIdx + slot];
                var row = new SKRect(body.Left, listTop + slot * (rowH + gap), body.Right, listTop + slot * (rowH + gap) + rowH);
                bool rowHover = (frame.HoveredControl is NotchControlId.FocusAgent or NotchControlId.DismissAgent) &&
                                frame.HoveredIndex == startIdx + slot;

                const float rowRadius = 13f;
                float savedRowBorderW = _chipBorderPaint.StrokeWidth;
                _chipBgPaint.Color = baseTone.WithAlpha((byte)((rowHover ? 26 : 15) * alphaFactor));
                _chipBorderPaint.Color = baseTone.WithAlpha((byte)((rowHover ? 42 : 20) * alphaFactor));
                _chipBorderPaint.StrokeWidth = 0.75f;
                canvas.DrawRoundRect(row, rowRadius, rowRadius, _chipBgPaint);
                canvas.DrawRoundRect(row, rowRadius, rowRadius, _chipBorderPaint);
                _chipBorderPaint.StrokeWidth = savedRowBorderW;

                SKColor badgeCol = ag.Status switch
                {
                    AgentRunStatus.NeedsYou => new SKColor(255, 159, 10),
                    AgentRunStatus.Done => new SKColor(48, 209, 88),
                    _ => new SKColor(10, 132, 255)
                };

                if (ag.Status == AgentRunStatus.NeedsYou)
                {
                    _chipBgPaint.Color = badgeCol.WithAlpha((byte)(16 * alphaFactor));
                    canvas.DrawRoundRect(row, rowRadius, rowRadius, _chipBgPaint);
                    _dotPaint.Color = badgeCol.WithAlpha((byte)(230 * alphaFactor));
                    var accentBar = new SKRect(row.Left + 3f, row.Top + 10f, row.Left + 5.5f, row.Bottom - 10f);
                    canvas.DrawRoundRect(accentBar, 1.25f, 1.25f, _dotPaint);
                }

                // Dismiss control on hover for Done entries, otherwise full-row focuses IDE/terminal window
                SKRect closeBtn = SKRect.Empty;
                float rightEdge = row.Right - 11f;
                if (ag.Status == AgentRunStatus.Done)
                {
                    float cSz = 16f;
                    closeBtn = new SKRect(row.Right - cSz - 7f, row.MidY - cSz / 2f, row.Right - 7f, row.MidY + cSz / 2f);
                    dynamicHits.Add(new NotchDynamicHit(closeBtn, NotchControlId.DismissAgent, Index: startIdx + slot, Url: ag.Id));
                    rightEdge = closeBtn.Left - 6f;
                }

                var focusHit = new SKRect(row.Left, row.Top, rightEdge + 4f, row.Bottom);
                dynamicHits.Add(new NotchDynamicHit(focusHit, NotchControlId.FocusAgent, Index: startIdx + slot, Url: ag.Id));

                // Left 30x30 brand squircle + status ring/badge matching notchpixel-06-agents.jpg
                float iconSz = Math.Clamp(rowH * 0.68f, 24f, 30f);
                var iconBox = new SKRect(row.Left + 9f, row.MidY - iconSz / 2f, row.Left + 9f + iconSz, row.MidY + iconSz / 2f);
                DrawAgentBrandSquircle(canvas, iconBox, ag, badgeCol, frame.AnimationPhase, frame.TextColor, isLight, alphaFactor);

                DateTimeOffset activityAt = ag.Status == AgentRunStatus.Working ? ag.StartedAt : ag.UpdatedAt;
                TimeSpan elapsed = DateTimeOffset.Now - activityAt;
                if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
                string timeStr = elapsed.TotalSeconds < 60
                    ? (ag.Status == AgentRunStatus.Working ? $"{Math.Max(1, (int)elapsed.TotalSeconds)}s" : "now")
                    : elapsed.TotalMinutes < 60
                        ? $"{(int)elapsed.TotalMinutes}m"
                        : elapsed.TotalHours < 24
                            ? $"{(int)elapsed.TotalHours}h"
                            : $"{(int)elapsed.TotalDays}d";
                SKColor primaryInk = isLight ? frame.TextColor : new SKColor(235, 235, 245);
                _textPaint.Color = primaryInk.WithAlpha((byte)(138 * alphaFactor));
                canvas.DrawText(timeStr, rightEdge, row.Top + rowH * 0.42f, SKTextAlign.Right, _smallMediumFont, _textPaint);

                string wsLabel = FitTextWithEllipsis(ag.Workspace, _smallFont, 82f);
                float wsW = MeasureTextWithFallback(wsLabel, _smallFont);
                DrawLucideIcon(canvas, Lucide.Folder, rightEdge - wsW - 8f, row.Top + rowH * 0.72f, 9f, primaryInk.WithAlpha((byte)(118 * alphaFactor)), 1.4f);
                _textPaint.Color = primaryInk.WithAlpha((byte)(130 * alphaFactor));
                DrawTextWithFallback(canvas, wsLabel, rightEdge, row.Top + rowH * 0.78f, SKTextAlign.Right, _smallFont, _textPaint);

                float rightReserve = MathF.Max(_smallMediumFont.MeasureText(timeStr), wsW + 16f) + 18f;
                float textL = iconBox.Right + 10f;
                float maxW = MathF.Max(40f, rightEdge - rightReserve - textL);

                _textPaint.Color = primaryInk.WithAlpha((byte)(244 * alphaFactor));
                DrawTextWithFallback(canvas, FitTextWithEllipsis(ag.Name, _compactFont, maxW), textL, row.Top + rowH * 0.42f, SKTextAlign.Left, _compactFont, _textPaint);

                SKColor actionCol = ag.Status switch
                {
                    AgentRunStatus.NeedsYou => new SKColor(251, 191, 36),
                    AgentRunStatus.Done => new SKColor(74, 222, 128),
                    _ => frame.TextColor
                };
                float actionTextLeft = textL;
                if (ag.Status == AgentRunStatus.Done)
                {
                    float chkX = textL + 4.5f;
                    float chkY = row.Top + rowH * 0.72f;
                    _strokePaint.Color = actionCol.WithAlpha((byte)(235 * alphaFactor));
                    _strokePaint.StrokeWidth = 1.55f;
                    _strokePaint.StrokeCap = SKStrokeCap.Round;
                    _strokePaint.StrokeJoin = SKStrokeJoin.Round;
                    canvas.DrawLine(chkX - 3.2f, chkY + 0.2f, chkX - 1.0f, chkY + 2.4f, _strokePaint);
                    canvas.DrawLine(chkX - 1.0f, chkY + 2.4f, chkX + 3.4f, chkY - 2.3f, _strokePaint);
                    actionTextLeft = textL + 13f;
                }
                else if (ag.Status == AgentRunStatus.NeedsYou)
                {
                    float ndX = textL + 3.5f;
                    float ndY = row.Top + rowH * 0.72f;
                    _strokePaint.Color = actionCol.WithAlpha((byte)(240 * alphaFactor));
                    _strokePaint.StrokeWidth = 1.65f;
                    _strokePaint.StrokeCap = SKStrokeCap.Round;
                    canvas.DrawLine(ndX, ndY - 3.2f, ndX, ndY + 0.6f, _strokePaint);
                    canvas.DrawLine(ndX, ndY + 2.6f, ndX, ndY + 2.8f, _strokePaint);
                    actionTextLeft = textL + 11f;
                }
                float actionMaxW = MathF.Max(28f, maxW - (actionTextLeft - textL));
                _textPaint.Color = (ag.Status == AgentRunStatus.NeedsYou
                    ? actionCol
                    : frame.TextColor).WithAlpha((byte)((ag.Status == AgentRunStatus.Working ? 184 : 228) * alphaFactor));
                DrawTextWithFallback(canvas, FitTextWithEllipsis(ag.ActionText, _smallMediumFont, actionMaxW), actionTextLeft, row.Top + rowH * 0.78f, SKTextAlign.Left, _smallMediumFont, _textPaint);

                if (ag.Status == AgentRunStatus.Done && !closeBtn.IsEmpty)
                {
                    bool hoverClose = frame.HoveredControl == NotchControlId.DismissAgent && frame.HoveredIndex == startIdx + slot;
                    if (hoverClose || rowHover)
                    {
                        DrawGlassChip(canvas, closeBtn, closeBtn.Width / 2f, active: false, hovered: hoverClose, frame.AccentColor, frame.TextColor, isLight, alphaFactor);
                    }
                    _strokePaint.Color = frame.TextColor.WithAlpha((byte)((hoverClose ? 245 : rowHover ? 195 : 115) * alphaFactor));
                    _strokePaint.StrokeWidth = 1.35f;
                    _strokePaint.StrokeCap = SKStrokeCap.Round;
                    canvas.DrawLine(closeBtn.MidX - 2.8f, closeBtn.MidY - 2.8f, closeBtn.MidX + 2.8f, closeBtn.MidY + 2.8f, _strokePaint);
                    canvas.DrawLine(closeBtn.MidX + 2.8f, closeBtn.MidY - 2.8f, closeBtn.MidX - 2.8f, closeBtn.MidY + 2.8f, _strokePaint);
                }
            }
        }

        return BuildModuleHitLayout(isInteractive, tabMusic, tabControls, tabNotifications, tabWidgets, paletteToggle, openSettings, dynamicHits);
    }

    private void DrawAgentBrandSquircle(
        SKCanvas canvas,
        SKRect box,
        AgentStatusItem ag,
        SKColor statusColor,
        float phase,
        SKColor textColor,
        bool isLight,
        float alphaFactor)
    {
        bool isClaude = ag.Name.Contains("Claude", StringComparison.OrdinalIgnoreCase);
        bool isCodex = ag.Name.Contains("Codex", StringComparison.OrdinalIgnoreCase);
        bool isAntigravity = ag.Name.Contains("Antigravity", StringComparison.OrdinalIgnoreCase);
        bool isCursorOrCode = ag.Name.Contains("Cursor", StringComparison.OrdinalIgnoreCase) ||
                              ag.Name.Contains("Code", StringComparison.OrdinalIgnoreCase);

        SKColor fillCol = isClaude
            ? new SKColor(38, 24, 21)
            : isCodex
                ? new SKColor(18, 22, 34)
                : isAntigravity
                    ? new SKColor(20, 27, 40)
                    : new SKColor(24, 26, 32);
        SKColor glyphCol = isClaude
            ? new SKColor(232, 123, 86)
            : isCodex
                ? new SKColor(102, 126, 255)
                : isAntigravity
                    ? new SKColor(56, 189, 248)
                    : isCursorOrCode
                        ? new SKColor(96, 165, 250)
                        : (isLight ? textColor : new SKColor(228, 232, 240));

        _dotPaint.Color = (isLight ? new SKColor(235, 238, 246) : fillCol).WithAlpha((byte)(242 * alphaFactor));
        canvas.DrawRoundRect(box, 8.5f, 8.5f, _dotPaint);
        _borderPaint.Color = (isLight ? SKColors.Black : SKColors.White).WithAlpha((byte)(24 * alphaFactor));
        _borderPaint.StrokeWidth = 1f;
        canvas.DrawRoundRect(box, 8.5f, 8.5f, _borderPaint);

        if (isClaude)
        {
            // 8-ray Claude starburst emblem
            _strokePaint.Color = glyphCol.WithAlpha((byte)(245 * alphaFactor));
            _strokePaint.StrokeWidth = 1.65f;
            float r = box.Width * 0.27f;
            for (int k = 0; k < 4; k++)
            {
                float ang = k * MathF.PI / 4f;
                float dx = MathF.Cos(ang) * r;
                float dy = MathF.Sin(ang) * r;
                canvas.DrawLine(box.MidX - dx, box.MidY - dy, box.MidX + dx, box.MidY + dy, _strokePaint);
            }
        }
        else if (isCodex)
        {
            var iconRect = new SKRect(box.Left + 2.4f, box.Top + 2.4f, box.Right - 2.4f, box.Bottom - 2.4f);
            DrawCodexCloudIcon(canvas, iconRect, (byte)(252 * alphaFactor));
        }
        else if (isAntigravity)
        {
            DrawLucideIcon(canvas, Lucide.Sparkles, box.MidX, box.MidY, box.Width * 0.50f, glyphCol.WithAlpha((byte)(245 * alphaFactor)), 1.65f);
        }
        else
        {
            DrawLucideIcon(canvas, Lucide.Terminal, box.MidX, box.MidY, box.Width * 0.48f, glyphCol.WithAlpha((byte)(238 * alphaFactor)), 1.75f);
        }

        if (ag.Status == AgentRunStatus.Working)
        {
            // Sweeping live activity arc while Working
            _strokePaint.Color = (isClaude || isCodex ? glyphCol : statusColor).WithAlpha((byte)(220 * alphaFactor));
            _strokePaint.StrokeWidth = 1.65f;
            float sweepStart = (phase * 190f) % 360f;
            canvas.DrawArc(box, sweepStart, 115f, false, _strokePaint);
        }
        else if (ag.Status == AgentRunStatus.NeedsYou)
        {
            _borderPaint.Color = statusColor.WithAlpha((byte)(175 * alphaFactor));
            _borderPaint.StrokeWidth = 1.3f;
            canvas.DrawRoundRect(box, 8.5f, 8.5f, _borderPaint);
            _borderPaint.StrokeWidth = 1f;
        }
    }

    internal static void DrawCodexCloudIcon(SKCanvas canvas, SKRect box, byte alpha)
    {
        float w = box.Width;
        float h = box.Height;
        if (w <= 1f || h <= 1f) return;

        using var cloudPath = new SKPath();
        void AddLobe(float nx, float ny, float nr) =>
            cloudPath.AddCircle(box.Left + w * nx, box.Top + h * ny, w * nr);

        // Multi-lobed organic Codex cloud silhouette matching reference icon
        AddLobe(0.55f, 0.305f, 0.215f);
        AddLobe(0.305f, 0.345f, 0.145f);
        AddLobe(0.205f, 0.520f, 0.155f);
        AddLobe(0.315f, 0.695f, 0.140f);
        AddLobe(0.560f, 0.720f, 0.185f);
        AddLobe(0.760f, 0.565f, 0.165f);
        AddLobe(0.730f, 0.390f, 0.130f);
        AddLobe(0.490f, 0.530f, 0.220f);

        using var grad = SKShader.CreateLinearGradient(
            new SKPoint(box.Left + w * 0.16f, box.Top + h * 0.14f),
            new SKPoint(box.Left + w * 0.85f, box.Top + h * 0.86f),
            new[]
            {
                new SKColor(168, 174, 255, alpha),
                new SKColor(102, 126, 255, alpha),
                new SKColor(43, 82, 255, alpha)
            },
            new[] { 0f, 0.48f, 1f },
            SKShaderTileMode.Clamp);

        using var fillPaint = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Fill,
            Shader = grad
        };
        canvas.DrawPath(cloudPath, fillPaint);

        float cx = box.Left + w * 0.49f;
        float cy = box.Top + h * 0.535f;
        float s = MathF.Min(w, h);
        using var glyphPaint = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            Color = new SKColor(255, 255, 255, alpha),
            StrokeWidth = MathF.Max(1.7f, s * 0.092f),
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round
        };
        using var chevron = new SKPath();
        chevron.MoveTo(cx - s * 0.175f, cy - s * 0.115f);
        chevron.LineTo(cx - s * 0.045f, cy - s * 0.008f);
        chevron.LineTo(cx - s * 0.175f, cy + s * 0.098f);
        canvas.DrawPath(chevron, glyphPaint);
        canvas.DrawLine(cx + s * 0.020f, cy + s * 0.105f, cx + s * 0.185f, cy + s * 0.105f, glyphPaint);
    }

    private float DrawAgentFilterPill(
        SKCanvas canvas,
        float x,
        float top,
        float h,
        SKColor tintColor,
        SKColor labelColor,
        string label,
        NotchControlId kind,
        bool isSelected,
        bool hasItems,
        bool hovered,
        SKColor textColor,
        bool isLight,
        float alphaFactor,
        List<NotchDynamicHit> dynamicHits)
    {
        float w = _smallMediumFont.MeasureText(label) + 21f;
        var r = new SKRect(x, top, x + w, top + h);
        dynamicHits.Add(new NotchDynamicHit(r, kind));

        SKColor baseTone = isLight ? SKColors.Black : SKColors.White;
        if (isSelected)
        {
            float savedBorderW = _chipBorderPaint.StrokeWidth;
            _chipBgPaint.Color = baseTone.WithAlpha((byte)((isLight ? 32 : 38) * alphaFactor));
            _chipBorderPaint.Color = baseTone.WithAlpha((byte)((isLight ? 42 : 48) * alphaFactor));
            _chipBorderPaint.StrokeWidth = 0.75f;
            canvas.DrawRoundRect(r, h * 0.5f, h * 0.5f, _chipBgPaint);
            canvas.DrawRoundRect(r, h * 0.5f, h * 0.5f, _chipBorderPaint);
            _chipBorderPaint.StrokeWidth = savedBorderW;
        }
        else if (hovered)
        {
            _chipBgPaint.Color = baseTone.WithAlpha((byte)(18 * alphaFactor));
            canvas.DrawRoundRect(r, h * 0.5f, h * 0.5f, _chipBgPaint);
        }

        // Calm 4.5px status indicator dot (Apple/Linear style, no loud mini-icons)
        _dotPaint.Color = (hasItems || isSelected ? tintColor : baseTone).WithAlpha((byte)((hasItems || isSelected ? 235 : 75) * alphaFactor));
        canvas.DrawCircle(r.Left + 8.5f, r.MidY, 2.25f, _dotPaint);

        SKColor ink = isLight ? textColor : new SKColor(235, 235, 245);
        _textPaint.Color = ink.WithAlpha((byte)((isSelected ? 248 : hasItems ? 225 : 135) * alphaFactor));
        canvas.DrawText(label, r.Left + 14.5f, r.MidY + 3.4f, SKTextAlign.Left, _smallMediumFont, _textPaint);
        return w;
    }

    // =========================================================================
    // 3. FILE SHELF & SEND TO PHONE QR TAB (matching shelf.webp)
    // =========================================================================
    private NotchHitLayout DrawShelfTab(
        SKCanvas canvas,
        SKRect body,
        NotchRenderFrame frame,
        float alphaFactor,
        bool isInteractive,
        SKRect tabMusic,
        SKRect tabControls,
        SKRect tabNotifications,
        SKRect tabWidgets,
        SKRect paletteToggle,
        SKRect openSettings,
        List<NotchDynamicHit> dynamicHits)
    {
        bool isLight = NotchThemes.IsLightTheme(frame.BackgroundColor);
        byte a = (byte)(frame.TextColor.Alpha * alphaFactor);
        byte subA = (byte)(155 * alphaFactor);
        FileShelfState shelf = frame.Shelf;

        float barH = 26f;
        _textPaint.Color = frame.TextColor.WithAlpha(a);
        canvas.DrawText("Shelf", body.Left, body.Top + 17f, SKTextAlign.Left, _compactFont, _textPaint);
        float shelfTitleW = _compactFont.MeasureText("Shelf");
        _textPaint.Color = frame.TextColor.WithAlpha(subA);

        var clearBtn = new SKRect(body.Right - 26f, body.Top, body.Right, body.Top + barH);
        var addBtn = new SKRect(clearBtn.Left - 30f, body.Top, clearBtn.Left - 4f, body.Top + barH);
        var phoneBtn = new SKRect(addBtn.Left - 116f, body.Top, addBtn.Left - 8f, body.Top + barH);

        string countText = shelf.Files.Count == 0
            ? "\u00B7 Empty"
            : (!shelf.IsPhoneTransferActive && !string.IsNullOrWhiteSpace(shelf.StatusNote)
                ? $"\u00B7 {shelf.StatusNote}"
                : $"\u00B7 {shelf.Files.Count} {(shelf.Files.Count == 1 ? "file" : "files")}");
        float subMaxW = MathF.Max(20f, phoneBtn.Left - (body.Left + shelfTitleW + 6f) - 8f);
        canvas.DrawText(FitTextWithEllipsis(countText, _smallFont, subMaxW), body.Left + shelfTitleW + 6f, body.Top + 17f, SKTextAlign.Left, _smallFont, _textPaint);

        dynamicHits.Add(new NotchDynamicHit(phoneBtn, NotchControlId.ShelfSendToPhone));
        dynamicHits.Add(new NotchDynamicHit(addBtn, NotchControlId.ShelfAddFiles));
        dynamicHits.Add(new NotchDynamicHit(clearBtn, NotchControlId.ShelfClearAll));

        // Signature bright off-white "Send to phone" pill (matching shelf.webp / vid_phone_1.jpg)
        bool phoneHovered = frame.HoveredControl == NotchControlId.ShelfSendToPhone;
        SKColor phoneBg = isLight ? new SKColor(28, 30, 36) : new SKColor(239, 237, 232);
        _dotPaint.Color = phoneBg.WithAlpha((byte)((phoneHovered || shelf.IsPhoneTransferActive ? 255 : 242) * alphaFactor));
        canvas.DrawRoundRect(phoneBtn, barH / 2f, barH / 2f, _dotPaint);

        if (shelf.IsPhoneTransferActive)
        {
            _strokePaint.Color = frame.AccentColor.WithAlpha((byte)(220 * alphaFactor));
            _strokePaint.StrokeWidth = 1.4f;
            canvas.DrawRoundRect(phoneBtn, barH / 2f, barH / 2f, _strokePaint);
        }

        SKColor phoneInk = NotchThemes.IsLightTheme(phoneBg)
            ? new SKColor(15, 16, 20)
            : SKColors.White;
        SKImageFilter? savedFilter = _textPaint.ImageFilter;
        if (!isLight) _textPaint.ImageFilter = null;
        DrawLucideIcon(canvas, Lucide.Smartphone, phoneBtn.Left + 15f, phoneBtn.MidY, 12.5f, phoneInk.WithAlpha((byte)(245 * alphaFactor)), 1.75f);
        _textPaint.Color = phoneInk.WithAlpha((byte)(245 * alphaFactor));
        canvas.DrawText("Send to phone", phoneBtn.Left + 25f, phoneBtn.MidY + 3.6f, SKTextAlign.Left, _smallMediumFont, _textPaint);
        _textPaint.ImageFilter = savedFilter;

        DrawGlassChip(canvas, addBtn, 9f, active: false, hovered: frame.HoveredControl == NotchControlId.ShelfAddFiles, frame.AccentColor, frame.TextColor, isLight, alphaFactor);
        DrawLucideIcon(canvas, Lucide.Upload, addBtn.MidX, addBtn.MidY, 13f, frame.TextColor.WithAlpha((byte)(220 * alphaFactor)), 1.7f);

        DrawGlassChip(canvas, clearBtn, 9f, active: false, hovered: frame.HoveredControl == NotchControlId.ShelfClearAll, new SKColor(239, 68, 68), frame.TextColor, isLight, alphaFactor);
        DrawLucideIcon(canvas, Lucide.Trash2, clearBtn.MidX, clearBtn.MidY, 13f, frame.TextColor.WithAlpha((byte)((frame.HoveredControl == NotchControlId.ShelfClearAll ? 245 : 185) * alphaFactor)), 1.7f);

        float contentTop = body.Top + barH + 8f;
        var contentRect = new SKRect(body.Left, contentTop, body.Right, body.Bottom);

        if (shelf.Files.Count == 0)
        {
            DrawDashedRoundedRect(
                canvas, contentRect, 13f,
                (isLight ? SKColors.Black : SKColors.White).WithAlpha((byte)(10 * alphaFactor)),
                (isLight ? SKColors.Black : SKColors.White).WithAlpha((byte)(48 * alphaFactor)));
            _textPaint.Color = frame.TextColor.WithAlpha(a);
            string emptyHead = !string.IsNullOrWhiteSpace(shelf.StatusNote) && !shelf.IsPhoneTransferActive
                ? shelf.StatusNote
                : "Drop files on the notch or click Upload";
            canvas.DrawText(emptyHead, contentRect.MidX, contentRect.MidY - 2f, SKTextAlign.Center, _compactFont, _textPaint);
            _textPaint.Color = frame.TextColor.WithAlpha(subA);
            canvas.DrawText(
                shelf.IsPhoneTransferActive ? "Vertical QR code open \u00B7 Drop more files anytime" : "Keep files ready or transfer over Wi-Fi with QR",
                contentRect.MidX, contentRect.MidY + 14f, SKTextAlign.Center, _smallFont, _textPaint);
        }
        else
        {
            const int maxCards = 5;
            int count = Math.Min(maxCards, shelf.Files.Count);
            const float gap = 6f;
            float tileW = (contentRect.Width - gap * (maxCards - 1)) / maxCards;
            for (int i = 0; i < count; i++)
            {
                ShelfFileItem f = shelf.Files[i];
                var tile = new SKRect(contentRect.Left + i * (tileW + gap), contentRect.Top, contentRect.Left + i * (tileW + gap) + tileW, contentRect.Bottom);
                bool tileHover = frame.HoveredItemId == f.Id;
                if (tileHover)
                {
                    DrawGlassCard(canvas, tile, 11f, isLight, alphaFactor * 0.95f);
                }

                var rmBtn = new SKRect(tile.Right - 17f, tile.Top + 2f, tile.Right - 2f, tile.Top + 17f);
                dynamicHits.Add(new NotchDynamicHit(rmBtn, NotchControlId.ShelfRemoveFile, ItemId: f.Id));
                dynamicHits.Add(new NotchDynamicHit(tile, NotchControlId.ShelfOpenFile, ItemId: f.Id));

                float icoSz = Math.Clamp(tile.Height * 0.62f, 40f, 52f);
                var icoRect = new SKRect(tile.MidX - icoSz * 0.5f, tile.Top + 4f, tile.MidX + icoSz * 0.5f, tile.Top + 4f + icoSz);
                DrawShelfItemIcon(canvas, f, icoRect, alphaFactor);

                if (tileHover)
                {
                    _dotPaint.Color = new SKColor(15, 18, 24, (byte)(210 * alphaFactor));
                    canvas.DrawCircle(rmBtn.MidX, rmBtn.MidY, 7f, _dotPaint);
                    _textPaint.Color = SKColors.White.WithAlpha((byte)(240 * alphaFactor));
                canvas.DrawText("\u00D7", rmBtn.MidX, rmBtn.MidY + 3.5f, SKTextAlign.Center, _smallFont, _textPaint);
                }

                string label = FitMiddleEllipsis(f.FileName, _smallFont, tile.Width - 6f);
                _textPaint.Color = frame.TextColor.WithAlpha(a);
                canvas.DrawText(label, tile.MidX, tile.Bottom - 5f, SKTextAlign.Center, _smallFont, _textPaint);
            }
        }

        return BuildModuleHitLayout(isInteractive, tabMusic, tabControls, tabNotifications, tabWidgets, paletteToggle, openSettings, dynamicHits);
    }

    private void DrawShelfItemIcon(SKCanvas canvas, ShelfFileItem f, SKRect rect, float alphaFactor)
    {
        byte a255 = (byte)(255 * alphaFactor);
        if (f.IsDirectory)
        {
            // Golden macOS-style folder icon (matches shelf.webp / vid_phone_1.jpg)
            float w = rect.Width * 0.94f;
            float h = rect.Height * 0.78f;
            float l = rect.MidX - w * 0.5f;
            float t = rect.MidY - h * 0.45f;
            var backRect = new SKRect(l, t + h * 0.12f, l + w, t + h);
            var tabRect = new SKRect(l, t, l + w * 0.44f, t + h * 0.28f);
            _dotPaint.Color = new SKColor(217, 138, 18, a255);
            canvas.DrawRoundRect(tabRect, 4.5f, 4.5f, _dotPaint);
            canvas.DrawRoundRect(backRect, 6f, 6f, _dotPaint);

            var frontRect = new SKRect(l, t + h * 0.22f, l + w, t + h);
            using var folderGrad = SKShader.CreateLinearGradient(
                new SKPoint(frontRect.MidX, frontRect.Top),
                new SKPoint(frontRect.MidX, frontRect.Bottom),
                new[] { new SKColor(255, 214, 102, a255), new SKColor(245, 168, 36, a255) },
                SKShaderTileMode.Clamp);
            _dotPaint.Shader = folderGrad;
            canvas.DrawRoundRect(frontRect, 6f, 6f, _dotPaint);
            _dotPaint.Shader = null;
            return;
        }

        if (f.Thumbnail is not null)
        {
            // Crisp white Polaroid-style photo frame with inner cover-cropped image
            var frameRect = new SKRect(rect.Left + 2f, rect.Top + 2f, rect.Right - 2f, rect.Bottom - 2f);
            _dotPaint.Color = new SKColor(246, 246, 248, a255);
            canvas.DrawRoundRect(frameRect, 4f, 4f, _dotPaint);
            var photoRect = new SKRect(frameRect.Left + 3f, frameRect.Top + 3f, frameRect.Right - 3f, frameRect.Bottom - 6f);
            canvas.Save();
            _clipPath.Reset();
            _clipPath.AddRoundRect(photoRect, 2f, 2f);
            canvas.ClipPath(_clipPath, SKClipOperation.Intersect, antialias: true);
            _imagePaint.Color = SKColors.White.WithAlpha(a255);
            DrawCoverImage(canvas, f.Thumbnail, photoRect, _imagePaint);
            _imagePaint.Color = SKColors.White;
            canvas.Restore();
            return;
        }

        string ext = f.ExtensionBadge.ToUpperInvariant();
        if (ext is "MP4" or "MKV" or "MOV" or "WEBM" or "AVI")
        {
            // Dark filmstrip frame with blue screen & white play icon (shelf.webp)
            var film = new SKRect(rect.Left + 1f, rect.Top + 4f, rect.Right - 1f, rect.Bottom - 4f);
            _dotPaint.Color = new SKColor(28, 30, 38, a255);
            canvas.DrawRoundRect(film, 6f, 6f, _dotPaint);
            var inner = new SKRect(film.Left + 3f, film.Top + 6f, film.Right - 3f, film.Bottom - 6f);
            using var vidGrad = SKShader.CreateLinearGradient(
                new SKPoint(inner.Left, inner.Top), new SKPoint(inner.Right, inner.Bottom),
                new[] { new SKColor(59, 130, 246, a255), new SKColor(37, 99, 235, a255) }, SKShaderTileMode.Clamp);
            _dotPaint.Shader = vidGrad;
            canvas.DrawRoundRect(inner, 3.5f, 3.5f, _dotPaint);
            _dotPaint.Shader = null;

            // Perforations + center play circle
            _dotPaint.Color = new SKColor(180, 190, 210, (byte)(120 * alphaFactor));
            for (int px = 0; px < 5; px++)
            {
                float sx = film.Left + 5f + px * ((film.Width - 12f) / 4f);
                canvas.DrawRect(sx, film.Top + 2f, 2.5f, 2.2f, _dotPaint);
                canvas.DrawRect(sx, film.Bottom - 4.2f, 2.5f, 2.2f, _dotPaint);
            }
            _dotPaint.Color = new SKColor(255, 255, 255, (byte)(235 * alphaFactor));
            _iconPath.Reset();
            float pr = 5.5f;
            _iconPath.MoveTo(inner.MidX - pr * 0.45f, inner.MidY - pr * 0.72f);
            _iconPath.LineTo(inner.MidX + pr * 0.85f, inner.MidY);
            _iconPath.LineTo(inner.MidX - pr * 0.45f, inner.MidY + pr * 0.72f);
            _iconPath.Close();
            canvas.DrawPath(_iconPath, _dotPaint);
            return;
        }

        if (ext is "MP3" or "WAV" or "FLAC" or "OGG" or "M4A" or "AAC")
        {
            // Vinyl disc with coral-red center label (shelf.webp)
            float rad = MathF.Min(rect.Width, rect.Height) * 0.46f;
            _dotPaint.Color = new SKColor(28, 30, 36, a255);
            canvas.DrawCircle(rect.MidX, rect.MidY, rad, _dotPaint);
            _strokePaint.Color = new SKColor(255, 255, 255, (byte)(36 * alphaFactor));
            _strokePaint.StrokeWidth = 0.8f;
            canvas.DrawCircle(rect.MidX, rect.MidY, rad * 0.74f, _strokePaint);
            _dotPaint.Color = new SKColor(244, 63, 94, a255);
            canvas.DrawCircle(rect.MidX, rect.MidY, rad * 0.36f, _dotPaint);
            _dotPaint.Color = new SKColor(15, 16, 20, a255);
            canvas.DrawCircle(rect.MidX, rect.MidY, rad * 0.11f, _dotPaint);
            return;
        }

        // Document page with folded dog-ear corner & bold colored badge pill
        float dw = rect.Width * 0.78f;
        float dh = rect.Height * 0.92f;
        float dl = rect.MidX - dw * 0.5f;
        float dt = rect.MidY - dh * 0.5f;
        var docRect = new SKRect(dl, dt, dl + dw, dt + dh);
        SKColor badgeCol = ResolveExtColor(ext);
        SKColor pageBg = ext switch
        {
            "PDF" => new SKColor(253, 224, 224, a255),
            "ZIP" or "RAR" or "7Z" => new SKColor(250, 238, 212, a255),
            _ => new SKColor(238, 242, 250, a255)
        };
        _dotPaint.Color = pageBg;
        canvas.DrawRoundRect(docRect, 5f, 5f, _dotPaint);

        // Subtle document text lines near top
        _dotPaint.Color = new SKColor(148, 163, 184, (byte)(150 * alphaFactor));
        canvas.DrawRoundRect(new SKRect(dl + 6f, dt + 7f, dl + dw - 10f, dt + 9.2f), 1f, 1f, _dotPaint);
        canvas.DrawRoundRect(new SKRect(dl + 6f, dt + 12f, dl + dw - 7f, dt + 14.2f), 1f, 1f, _dotPaint);

        // Colored extension pill near bottom
        var pill = new SKRect(dl + 4f, docRect.Bottom - 16f, docRect.Right - 4f, docRect.Bottom - 4f);
        _dotPaint.Color = badgeCol.WithAlpha(a255);
        canvas.DrawRoundRect(pill, 4f, 4f, _dotPaint);
        _textPaint.Color = SKColors.White.WithAlpha(a255);
        canvas.DrawText(ext, pill.MidX, pill.MidY + 3.3f, SKTextAlign.Center, _smallFont, _textPaint);
    }

    private static string FitMiddleEllipsis(string text, SKFont font, float maxWidth)
    {
        if (string.IsNullOrEmpty(text) || font.MeasureText(text) <= maxWidth)
        {
            return text;
        }

        int dot = text.LastIndexOf('.');
        string ext = (dot > 0 && text.Length - dot <= 6) ? text[dot..] : string.Empty;
        string stem = ext.Length > 0 ? text[..dot] : text;
        string suffix = "…" + ext;
        int take = Math.Max(1, stem.Length - 1);
        while (take > 1 && font.MeasureText(stem[..take] + suffix) > maxWidth)
        {
            take--;
        }
        return stem[..take] + suffix;
    }

    private static SKColor ResolveExtColor(string ext) => ext switch
    {
        "PDF" => new(220, 38, 38),
        "ZIP" or "RAR" or "7Z" => new(217, 119, 6),
        "MP4" or "MKV" or "MOV" => new(59, 130, 246),
        "MP3" or "WAV" or "FLAC" => new(236, 72, 153),
        "DIR" => new(14, 165, 233),
        _ => new(59, 130, 246)
    };

    // =========================================================================
    // 4. CLIPBOARD HISTORY TAB (matching clipboard-all.webp)
    // =========================================================================
    private NotchHitLayout DrawClipboardTab(
        SKCanvas canvas,
        SKRect body,
        NotchRenderFrame frame,
        float alphaFactor,
        bool isInteractive,
        SKRect tabMusic,
        SKRect tabControls,
        SKRect tabNotifications,
        SKRect tabWidgets,
        SKRect paletteToggle,
        SKRect openSettings,
        List<NotchDynamicHit> dynamicHits)
    {
        bool isLight = NotchThemes.IsLightTheme(frame.BackgroundColor);
        byte a = (byte)(frame.TextColor.Alpha * alphaFactor);
        byte subA = (byte)(155 * alphaFactor);
        ClipboardState clip = frame.ClipboardState;

        var filters = new (string Label, ClipboardCategoryFilter Filter, NotchControlId Ctrl)[]
        {
            ("All", ClipboardCategoryFilter.All, NotchControlId.ClipFilterAll),
            ("Text", ClipboardCategoryFilter.Text, NotchControlId.ClipFilterText),
            ("Links", ClipboardCategoryFilter.Links, NotchControlId.ClipFilterLinks),
            ("Images", ClipboardCategoryFilter.Images, NotchControlId.ClipFilterImages),
            ("Files", ClipboardCategoryFilter.Files, NotchControlId.ClipFilterFiles),
            ("Pins", ClipboardCategoryFilter.Snippets, NotchControlId.ClipFilterSnippets)
        };

        float pillH = 22f;
        float fx = body.Left;
        foreach (var (label, filter, ctrl) in filters)
        {
            float pw = _smallMediumFont.MeasureText(label) + 15f;
            var pr = new SKRect(fx, body.Top, fx + pw, body.Top + pillH);
            bool active = clip.ActiveFilter == filter;
            bool hov = frame.HoveredControl == ctrl;
            dynamicHits.Add(new NotchDynamicHit(pr, ctrl));

            if (active)
            {
                _dotPaint.Color = (isLight ? new SKColor(28, 30, 36) : new SKColor(239, 237, 232)).WithAlpha((byte)(245 * alphaFactor));
                canvas.DrawRoundRect(pr, pillH / 2f, pillH / 2f, _dotPaint);
                SKImageFilter? savedFilter = _textPaint.ImageFilter;
                if (!isLight) _textPaint.ImageFilter = null;
                _textPaint.Color = (isLight ? SKColors.White : new SKColor(15, 16, 20)).WithAlpha((byte)(250 * alphaFactor));
                canvas.DrawText(label, pr.MidX, pr.MidY + 3.6f, SKTextAlign.Center, _smallMediumFont, _textPaint);
                _textPaint.ImageFilter = savedFilter;
            }
            else
            {
                DrawGlassChip(canvas, pr, pillH / 2f, active: false, hovered: hov, frame.AccentColor, frame.TextColor, isLight, alphaFactor);
                _textPaint.Color = frame.TextColor.WithAlpha((byte)((hov ? 235 : 185) * alphaFactor));
                canvas.DrawText(label, pr.MidX, pr.MidY + 3.6f, SKTextAlign.Center, _smallFont, _textPaint);
            }
            fx += pw + 4.5f;
        }

        var clearBtn = new SKRect(body.Right - 36f, body.Top, body.Right, body.Top + pillH);
        dynamicHits.Add(new NotchDynamicHit(clearBtn, NotchControlId.ClipClearAll));
        _textPaint.Color = frame.TextColor.WithAlpha((byte)((frame.HoveredControl == NotchControlId.ClipClearAll ? 250 : 175) * alphaFactor));
        canvas.DrawText("Clear", clearBtn.Right, clearBtn.MidY + 3.6f, SKTextAlign.Right, _smallMediumFont, _textPaint);

        var filtered = clip.ActiveFilter == ClipboardCategoryFilter.All
            ? clip.Items
            : clip.ActiveFilter == ClipboardCategoryFilter.Snippets
                ? clip.Items.Where(i => i.IsPinned).ToArray()
                : clip.Items.Where(i => i.Category == clip.ActiveFilter).ToArray();

        float gridTop = body.Top + pillH + 8f;
        if (filtered.Count == 0)
        {
            var empty = new SKRect(body.Left, gridTop, body.Right, body.Bottom);
            DrawGlassCard(canvas, empty, 12f, isLight, alphaFactor);
            _textPaint.Color = frame.TextColor.WithAlpha(a);
            canvas.DrawText("Clipboard history is empty", empty.MidX, empty.MidY - 2f, SKTextAlign.Center, _compactFont, _textPaint);
            _textPaint.Color = frame.TextColor.WithAlpha(subA);
            canvas.DrawText("Copy text, links, images, or files — click any card to recopy", empty.MidX, empty.MidY + 14f, SKTextAlign.Center, _smallFont, _textPaint);
        }
        else
        {
            const int cols = 3;
            const float gap = 8f;
            float cardW = (body.Width - gap * (cols - 1)) / cols;
            for (int i = 0; i < Math.Min(cols, filtered.Count); i++)
            {
                ClipboardEntryItem item = filtered[i];
                var card = new SKRect(body.Left + i * (cardW + gap), gridTop, body.Left + i * (cardW + gap) + cardW, body.Bottom);
                bool cardHover = frame.HoveredItemId == item.Id;
                DrawGlassCard(canvas, card, 12.5f, isLight, alphaFactor * (cardHover ? 1.18f : 1f));

                (SKColor catCol, string catIcon, string catLabel) = item.Category switch
                {
                    ClipboardCategoryFilter.Links => (new SKColor(56, 189, 248), Lucide.Globe, "Link"),
                    ClipboardCategoryFilter.Images => (new SKColor(34, 197, 94), Lucide.Image, "Image"),
                    ClipboardCategoryFilter.Files => (new SKColor(245, 158, 11), Lucide.File, "File"),
                    _ => (new SKColor(168, 85, 247), Lucide.Type, "Text")
                };

                // Top semantic color header band inside card (matching clipboard-all.webp)
                float hdrH = 22f;
                canvas.Save();
                _clipPath.Reset();
                _clipPath.AddRoundRect(card, 12.5f, 12.5f);
                canvas.ClipPath(_clipPath, SKClipOperation.Intersect, antialias: true);
                _dotPaint.Color = catCol.WithAlpha((byte)(42 * alphaFactor));
                canvas.DrawRect(new SKRect(card.Left, card.Top, card.Right, card.Top + hdrH), _dotPaint);
                canvas.Restore();

                var delBtn = new SKRect(card.Right - 18f, card.Top + 2f, card.Right - 3f, card.Top + 19f);
                var pinBtn = new SKRect(delBtn.Left - 15f, card.Top + 2f, delBtn.Left - 2f, card.Top + 19f);
                dynamicHits.Add(new NotchDynamicHit(delBtn, NotchControlId.ClipDeleteEntry, ItemId: item.Id));
                dynamicHits.Add(new NotchDynamicHit(pinBtn, NotchControlId.ClipPinEntry, ItemId: item.Id));
                dynamicHits.Add(new NotchDynamicHit(card, NotchControlId.ClipCopyEntry, ItemId: item.Id));

                DrawLucideIcon(canvas, catIcon, card.Left + 12f, card.Top + hdrH / 2f, 11.5f, catCol.WithAlpha((byte)(240 * alphaFactor)), 1.75f);
                _textPaint.Color = catCol.WithAlpha((byte)(240 * alphaFactor));
                canvas.DrawText(catLabel, card.Left + 21f, card.Top + hdrH / 2f + 3.5f, SKTextAlign.Left, _smallMediumFont, _textPaint);

                string timeLbl = string.Equals(frame.CopiedClipTitle, item.Title, StringComparison.Ordinal)
                    ? "Copied \u2713"
                    : FormatRelativeNotificationTime(item.CapturedAt);

                if (cardHover)
                {
                    SKColor pinCol = (item.IsPinned ? new SKColor(250, 204, 21) : frame.TextColor).WithAlpha((byte)(240 * alphaFactor));
                    DrawLucideIcon(canvas, Lucide.Pin, pinBtn.MidX, pinBtn.MidY, 10.5f, pinCol, 1.75f);
                    _textPaint.Color = frame.TextColor.WithAlpha((byte)(230 * alphaFactor));
                    canvas.DrawText("\u00D7", delBtn.MidX, delBtn.MidY + 3.5f, SKTextAlign.Center, _smallFont, _textPaint);
                }
                else
                {
                    float timeRight = item.IsPinned ? delBtn.Left - 2f : card.Right - 9f;
                    if (item.IsPinned)
                    {
                        DrawLucideIcon(canvas, Lucide.Pin, delBtn.MidX, delBtn.MidY, 10.5f, new SKColor(250, 204, 21).WithAlpha((byte)(245 * alphaFactor)), 1.75f);
                    }
                    _textPaint.Color = (string.Equals(frame.CopiedClipTitle, item.Title, StringComparison.Ordinal) ? new SKColor(52, 211, 153) : frame.TextColor).WithAlpha((byte)(190 * alphaFactor));
                    canvas.DrawText(timeLbl, timeRight, card.Top + hdrH / 2f + 3.5f, SKTextAlign.Right, _smallFont, _textPaint);
                }

                if (item.Category == ClipboardCategoryFilter.Images)
                {
                    var imgRect = new SKRect(card.Left + 1f, card.Top + hdrH, card.Right - 1f, card.Bottom - 1f);
                    if (item.Thumbnail is not null)
                    {
                        canvas.Save();
                        _clipPath.Reset();
                        _clipPath.AddRoundRect(card, 12.5f, 12.5f);
                        canvas.ClipPath(_clipPath, SKClipOperation.Intersect, antialias: true);

                        _imagePaint.Color = SKColors.White.WithAlpha((byte)(255 * alphaFactor));
                        DrawCoverImage(canvas, item.Thumbnail, imgRect, _imagePaint);
                        _imagePaint.Color = SKColors.White;

                        var scrimRect = new SKRect(imgRect.Left, imgRect.Bottom - 26f, imgRect.Right, imgRect.Bottom);
                        using var scrim = SKShader.CreateLinearGradient(
                            new SKPoint(scrimRect.MidX, scrimRect.Top),
                            new SKPoint(scrimRect.MidX, scrimRect.Bottom),
                            new[] { SKColors.Transparent, new SKColor(8, 10, 14, (byte)(195 * alphaFactor)) },
                            SKShaderTileMode.Clamp);
                        _dotPaint.Shader = scrim;
                        canvas.DrawRect(scrimRect, _dotPaint);
                        _dotPaint.Shader = null;

                        canvas.Restore();

                        string dimLabel = !string.IsNullOrWhiteSpace(item.Title) && item.Title.Contains('\u00D7')
                            ? item.Title
                            : $"{item.Thumbnail.Width} \u00D7 {item.Thumbnail.Height}";
                        _textPaint.Color = SKColors.White.WithAlpha((byte)(245 * alphaFactor));
                        canvas.DrawText(dimLabel, card.Left + 8f, card.Bottom - 7f, SKTextAlign.Left, _smallFont, _textPaint);
                    }
                    else
                    {
                        DrawLucideIcon(canvas, Lucide.Image, imgRect.MidX, imgRect.MidY - 6f, 20f, catCol.WithAlpha((byte)(170 * alphaFactor)), 1.6f);
                        _textPaint.Color = frame.TextColor.WithAlpha(subA);
                        canvas.DrawText(
                            !string.IsNullOrWhiteSpace(item.Title) ? item.Title : "Image unavailable",
                            imgRect.MidX, imgRect.MidY + 15f, SKTextAlign.Center, _smallFont, _textPaint);
                    }
                }
                else if (item.Category == ClipboardCategoryFilter.Files)
                {
                    var fBadge = new SKRect(card.Left + 10f, card.Top + hdrH + 9f, card.Left + 36f, card.Top + hdrH + 35f);
                    _dotPaint.Color = new SKColor(225, 29, 72).WithAlpha((byte)(235 * alphaFactor));
                    canvas.DrawRoundRect(fBadge, 7.5f, 7.5f, _dotPaint);
                    DrawLucideIcon(canvas, Lucide.File, fBadge.MidX, fBadge.MidY, 14f, SKColors.White.WithAlpha((byte)(248 * alphaFactor)), 1.75f);

                    _textPaint.Color = frame.TextColor.WithAlpha(a);
                    DrawTextWithFallback(canvas, FitTextWithEllipsis(item.Title, _smallMediumFont, card.Width - 18f), card.Left + 10f, fBadge.Bottom + 16f, SKTextAlign.Left, _smallMediumFont, _textPaint);
                    _textPaint.Color = frame.TextColor.WithAlpha(subA);
                    DrawTextWithFallback(canvas, FitTextWithEllipsis(item.PreviewText, _smallFont, card.Width - 18f), card.Left + 10f, card.Bottom - 7f, SKTextAlign.Left, _smallFont, _textPaint);
                }
                else
                {
                    _textPaint.Color = frame.TextColor.WithAlpha(a);
                    DrawTextWithFallback(canvas, FitTextWithEllipsis(item.Title, _smallMediumFont, card.Width - 18f), card.Left + 10f, card.Top + hdrH + 21f, SKTextAlign.Left, _smallMediumFont, _textPaint);
                    _textPaint.Color = frame.TextColor.WithAlpha(subA);
                    DrawTextWithFallback(canvas, FitTextWithEllipsis(item.PreviewText, _smallFont, card.Width - 18f), card.Left + 10f, card.Top + hdrH + 38f, SKTextAlign.Left, _smallFont, _textPaint);

                    _textPaint.Color = frame.TextColor.WithAlpha((byte)(145 * alphaFactor));
                    canvas.DrawText(item.IsPinned ? "Pinned clip" : "Click to paste", card.Left + 10f, card.Bottom - 7f, SKTextAlign.Left, _smallFont, _textPaint);
                }
            }
        }

        return BuildModuleHitLayout(isInteractive, tabMusic, tabControls, tabNotifications, tabWidgets, paletteToggle, openSettings, dynamicHits);
    }

    private static void DrawCoverImage(SKCanvas canvas, SKImage image, SKRect destRect, SKPaint paint)
    {
        if (image.Handle == 0 || image.Width <= 0 || image.Height <= 0 || destRect.Width <= 0 || destRect.Height <= 0)
        {
            return;
        }

        float srcAspect = image.Width / (float)image.Height;
        float dstAspect = destRect.Width / destRect.Height;
        SKRect srcRect;
        if (srcAspect > dstAspect)
        {
            float cropW = image.Height * dstAspect;
            float left = (image.Width - cropW) * 0.5f;
            srcRect = new SKRect(left, 0f, left + cropW, image.Height);
        }
        else
        {
            float cropH = image.Width / dstAspect;
            float top = (image.Height - cropH) * 0.5f;
            srcRect = new SKRect(0f, top, image.Width, top + cropH);
        }

        canvas.DrawImage(image, srcRect, destRect, LinearSampling, paint);
    }

    // =========================================================================
    // 5. LAUNCHER & CAPTURE TAB (matching launcher.webp proportions)
    // =========================================================================
    private NotchHitLayout DrawLauncherTab(
        SKCanvas canvas,
        SKRect body,
        NotchRenderFrame frame,
        float alphaFactor,
        bool isInteractive,
        SKRect tabMusic,
        SKRect tabControls,
        SKRect tabNotifications,
        SKRect tabWidgets,
        SKRect paletteToggle,
        SKRect openSettings,
        List<NotchDynamicHit> dynamicHits)
    {
        bool isLight = NotchThemes.IsLightTheme(frame.BackgroundColor);
        byte a = (byte)(frame.TextColor.Alpha * alphaFactor);
        byte subA = (byte)(165 * alphaFactor);
        LauncherState st = frame.Launcher;

        float actionH = 34f;
        const float gap = 7f;
        float actionW = (body.Width - gap * 3f) / 4f;

        var shotBtn = new SKRect(body.Left, body.Top, body.Left + actionW, body.Top + actionH);
        var snipBtn = new SKRect(shotBtn.Right + gap, body.Top, shotBtn.Right + gap + actionW, body.Top + actionH);
        var recBtn = new SKRect(snipBtn.Right + gap, body.Top, snipBtn.Right + gap + actionW, body.Top + actionH);
        var colBtn = new SKRect(recBtn.Right + gap, body.Top, body.Right, body.Top + actionH);

        dynamicHits.Add(new NotchDynamicHit(shotBtn, NotchControlId.LaunchScreenshot));
        dynamicHits.Add(new NotchDynamicHit(snipBtn, NotchControlId.LaunchSnip));
        dynamicHits.Add(new NotchDynamicHit(recBtn, NotchControlId.LaunchRecord));
        dynamicHits.Add(new NotchDynamicHit(colBtn, NotchControlId.LaunchColorPicker));

        DrawActionToolPill(canvas, shotBtn, Lucide.Camera, "Screenshot", isRecDot: false, active: false, hovered: frame.HoveredControl == NotchControlId.LaunchScreenshot, frame.AccentColor, frame.TextColor, isLight, alphaFactor);
        DrawActionToolPill(canvas, snipBtn, Lucide.Scissors, "Snip", isRecDot: false, active: false, hovered: frame.HoveredControl == NotchControlId.LaunchSnip, frame.AccentColor, frame.TextColor, isLight, alphaFactor);
        DrawActionToolPill(canvas, recBtn, null, st.IsRecording ? FormatTime(st.RecordingDuration) : "Record", isRecDot: true, active: st.IsRecording, hovered: frame.HoveredControl == NotchControlId.LaunchRecord, new SKColor(239, 68, 68), frame.TextColor, isLight, alphaFactor);
        DrawActionToolPill(canvas, colBtn, Lucide.Palette, st.LastPickedHex ?? "Color", isRecDot: false, active: false, hovered: frame.HoveredControl == NotchControlId.LaunchColorPicker, frame.AccentColor, frame.TextColor, isLight, alphaFactor);

        // Bottom row: 6 dashed square '+' slots + crisp label below each square (matching launcher.webp)
        float slotsTop = shotBtn.Bottom + 10f;
        const float slotGap = 10f;
        float slotW = (body.Width - slotGap * 5f) / 6f;
        float squareSz = Math.Clamp(MathF.Min(slotW - 4f, body.Bottom - slotsTop - 16f), 32f, 44f);
        for (int i = 0; i < 6; i++)
        {
            LauncherSlotConfig slot = i < st.Slots.Count ? st.Slots[i] : new LauncherSlotConfig(string.Empty, string.Empty);
            var sr = new SKRect(body.Left + i * (slotW + slotGap), slotsTop, body.Left + i * (slotW + slotGap) + slotW, body.Bottom);
            bool hasApp = !string.IsNullOrWhiteSpace(slot.TargetPath);
            bool hovered = frame.HoveredControl == NotchControlId.LaunchSlot && frame.HoveredIndex == i;
            dynamicHits.Add(new NotchDynamicHit(sr, NotchControlId.LaunchSlot, Index: i));

            var sq = new SKRect(sr.MidX - squareSz / 2f, slotsTop, sr.MidX + squareSz / 2f, slotsTop + squareSz);
            if (hasApp)
            {
                DrawGlassCard(canvas, sq, 11f, isLight, alphaFactor * (hovered ? 1.18f : 1f));
                float badgeSz = squareSz * 0.60f;
                var badge = new SKRect(sq.MidX - badgeSz / 2f, sq.MidY - badgeSz / 2f, sq.MidX + badgeSz / 2f, sq.MidY + badgeSz / 2f);
                _dotPaint.Color = ResolveAppBadgeColor(slot.Label).WithAlpha((byte)(235 * alphaFactor));
                canvas.DrawRoundRect(badge, 6f, 6f, _dotPaint);
                string ch = slot.Label.Trim()[0].ToString().ToUpperInvariant();
                _textPaint.Color = SKColors.White.WithAlpha((byte)(248 * alphaFactor));
                canvas.DrawText(ch, badge.MidX, badge.MidY + 4f, SKTextAlign.Center, _compactFont, _textPaint);

                _textPaint.Color = frame.TextColor.WithAlpha(a);
                canvas.DrawText(FitTextWithEllipsis(slot.Label, _smallFont, sr.Width), sr.MidX, sq.Bottom + 13f, SKTextAlign.Center, _smallFont, _textPaint);
            }
            else
            {
                DrawDashedRoundedRect(
                    canvas, sq, 11f,
                    (isLight ? SKColors.Black : SKColors.White).WithAlpha((byte)((hovered ? 22 : 10) * alphaFactor)),
                    (isLight ? SKColors.Black : SKColors.White).WithAlpha((byte)((hovered ? 115 : 52) * alphaFactor)));
                _textPaint.Color = frame.TextColor.WithAlpha((byte)((hovered ? 245 : 155) * alphaFactor));
                canvas.DrawText("+", sq.MidX, sq.MidY + 5f, SKTextAlign.Center, _headerFont, _textPaint);
                _textPaint.Color = frame.TextColor.WithAlpha(subA);
                canvas.DrawText("Add", sr.MidX, sq.Bottom + 13f, SKTextAlign.Center, _smallFont, _textPaint);
            }
        }

        return BuildModuleHitLayout(isInteractive, tabMusic, tabControls, tabNotifications, tabWidgets, paletteToggle, openSettings, dynamicHits);
    }

    private void DrawActionToolPill(SKCanvas canvas, SKRect rect, string? lucidePath, string label, bool isRecDot, bool active, bool hovered, SKColor accent, SKColor textColor, bool isLight, float alphaFactor)
    {
        DrawGlassChip(canvas, rect, 12f, active, hovered, accent, textColor, isLight, alphaFactor);
        float textW = _smallMediumFont.MeasureText(label);
        float totalW = 14f + 5f + textW;
        float startX = rect.MidX - totalW / 2f;

        if (isRecDot)
        {
            _dotPaint.Color = (active ? SKColors.White : new SKColor(239, 68, 68)).WithAlpha((byte)(248 * alphaFactor));
            canvas.DrawCircle(startX + 6f, rect.MidY, 4.3f, _dotPaint);
        }
        else if (lucidePath is not null)
        {
            DrawLucideIcon(canvas, lucidePath, startX + 7f, rect.MidY, 13f, (active ? SKColors.White : textColor).WithAlpha((byte)(235 * alphaFactor)), 1.75f);
        }

        _textPaint.Color = (active ? SKColors.White : textColor).WithAlpha((byte)(242 * alphaFactor));
        canvas.DrawText(FitTextWithEllipsis(label, _smallMediumFont, rect.Width - 24f), startX + 19f, rect.MidY + 3.8f, SKTextAlign.Left, _smallMediumFont, _textPaint);
    }

    // =========================================================================
    // 6. CALLS & GLOBAL MIC MUTE TAB (matching calls.webp)
    // =========================================================================
    private NotchHitLayout DrawCallsTab(
        SKCanvas canvas,
        SKRect body,
        NotchRenderFrame frame,
        float alphaFactor,
        bool isInteractive,
        SKRect tabMusic,
        SKRect tabControls,
        SKRect tabNotifications,
        SKRect tabWidgets,
        SKRect paletteToggle,
        SKRect openSettings,
        List<NotchDynamicHit> dynamicHits)
    {
        bool isLight = NotchThemes.IsLightTheme(frame.BackgroundColor);
        byte a = (byte)(frame.TextColor.Alpha * alphaFactor);
        byte subA = (byte)(160 * alphaFactor);
        CallsPrivacyState calls = frame.Calls;

        // Left: Live voice-reactive glowing circular Mic mute button (matching calls.webp)
        float leftW = Math.Clamp(body.Width * 0.31f, 104f, 130f);
        var micHit = new SKRect(body.Left, body.Top, body.Left + leftW, body.Bottom);
        dynamicHits.Add(new NotchDynamicHit(micHit, NotchControlId.CallsToggleMicMute));

        float micLvl = calls.IsMicMuted ? 0f : Math.Clamp(calls.MicInputLevel, 0f, 1f);
        SKColor micCol = calls.IsMicMuted ? new SKColor(239, 68, 68) : new SKColor(34, 197, 94);
        float outerR = Math.Clamp(body.Height * 0.265f, 22f, 29f);
        float circleY = body.Top + outerR + 8f;

        _dotPaint.Color = micCol.WithAlpha((byte)((18 + micLvl * 52f) * alphaFactor));
        canvas.DrawCircle(micHit.MidX, circleY, outerR + 4f + micLvl * 11f, _dotPaint);
        _dotPaint.Color = micCol.WithAlpha((byte)((32 + micLvl * 46f) * alphaFactor));
        canvas.DrawCircle(micHit.MidX, circleY, outerR + micLvl * 3.5f, _dotPaint);
        _strokePaint.Color = micCol.WithAlpha((byte)((205 + micLvl * 50f) * alphaFactor));
        _strokePaint.StrokeWidth = 1.6f + micLvl * 1.25f;
        canvas.DrawCircle(micHit.MidX, circleY, outerR - 3.5f, _strokePaint);

        if (!calls.IsMicMuted && micLvl > 0.02f)
        {
            var arcRect = new SKRect(micHit.MidX - outerR + 0.5f, circleY - outerR + 0.5f, micHit.MidX + outerR - 0.5f, circleY + outerR - 0.5f);
            _strokePaint.Color = new SKColor(110, 247, 165, (byte)(240 * alphaFactor));
            _strokePaint.StrokeWidth = 2.2f;
            canvas.DrawArc(arcRect, -90f, 360f * micLvl, false, _strokePaint);
        }

        DrawLucideIcon(canvas, calls.IsMicMuted ? Lucide.MicOff : Lucide.Mic, micHit.MidX, circleY, 19f, SKColors.White.WithAlpha((byte)(245 * alphaFactor)), 1.85f);

        _textPaint.Color = micCol.WithAlpha((byte)(245 * alphaFactor));
        canvas.DrawText(calls.IsMicMuted ? "Muted" : "Hearing you", micHit.MidX, circleY + outerR + 18f, SKTextAlign.Center, _smallMediumFont, _textPaint);
        _textPaint.Color = frame.TextColor.WithAlpha(subA);
        string subMic = calls.MicInUse
            ? $"{FormatTime(calls.CallElapsed)} \u00B7 Click to mute"
            : (calls.IsMicMuted ? "Click to unmute" : (micLvl > 0.05f ? "Voice active \u00B7 Mute" : "Click to mute"));
        canvas.DrawText(subMic, micHit.MidX, circleY + outerR + 33f, SKTextAlign.Center, _smallFont, _textPaint);

        float rightL = micHit.Right + 10f;

        // Live in-memory Camera Mirror view (not saved to disk, stops immediately on close)
        if (calls.IsCameraPreviewOpen)
        {
            var camArea = new SKRect(rightL, body.Top + 2f, body.Right, body.Bottom - 2f);
            DrawGlassCard(canvas, camArea, 13f, isLight, alphaFactor);

            if (calls.CameraPreviewFrame is SKImage camImg && camImg.Handle != 0)
            {
                canvas.Save();
                _clipPath.Reset();
                _clipPath.AddRoundRect(camArea, 13f, 13f);
                canvas.ClipPath(_clipPath, SKClipOperation.Intersect, antialias: true);

                float scale = MathF.Max(camArea.Width / camImg.Width, camArea.Height / camImg.Height);
                float drawW = camImg.Width * scale;
                float drawH = camImg.Height * scale;
                var dstRect = new SKRect(
                    camArea.MidX - drawW * 0.5f,
                    camArea.MidY - drawH * 0.5f,
                    camArea.MidX + drawW * 0.5f,
                    camArea.MidY + drawH * 0.5f);
                _imagePaint.Color = SKColors.White.WithAlpha((byte)(255 * alphaFactor));
                canvas.DrawImage(camImg, dstRect, LinearSampling, _imagePaint);
                _imagePaint.Color = SKColors.White;
                canvas.Restore();
            }
            else
            {
                DrawLucideIcon(canvas, Lucide.Video, camArea.MidX, camArea.MidY - 8f, 20f, frame.TextColor.WithAlpha(subA), 1.6f);
                string camMsg = string.IsNullOrEmpty(calls.CameraStatusNote) ? "Starting camera..." : calls.CameraStatusNote;
                _textPaint.Color = frame.TextColor.WithAlpha(a);
                canvas.DrawText(FitTextWithEllipsis(camMsg, _smallMediumFont, camArea.Width - 20f), camArea.MidX, camArea.MidY + 18f, SKTextAlign.Center, _smallMediumFont, _textPaint);
            }

            // Camera overlay border + compact Live pill + Close button
            _strokePaint.Color = SKColors.White.WithAlpha((byte)(42 * alphaFactor));
            _strokePaint.StrokeWidth = 1f;
            canvas.DrawRoundRect(camArea, 13f, 13f, _strokePaint);

            var livePill = new SKRect(camArea.Left + 6f, camArea.Top + 6f, MathF.Min(camArea.Right - 64f, camArea.Left + 134f), camArea.Top + 25f);
            _dotPaint.Color = new SKColor(10, 14, 22, (byte)(165 * alphaFactor));
            canvas.DrawRoundRect(livePill, 9.5f, 9.5f, _dotPaint);
            _dotPaint.Color = new SKColor(34, 197, 94, (byte)(245 * alphaFactor));
            canvas.DrawCircle(livePill.Left + 10f, livePill.MidY, 3f, _dotPaint);
            _textPaint.Color = SKColors.White.WithAlpha((byte)(235 * alphaFactor));
            canvas.DrawText(FitTextWithEllipsis(calls.CameraPreviewFrame is not null ? "Mirror \u00B7 Live" : calls.CameraName, _smallFont, livePill.Width - 22f), livePill.Left + 17f, livePill.MidY + 3.5f, SKTextAlign.Left, _smallFont, _textPaint);

            var closeCamBtn = new SKRect(camArea.Right - 56f, camArea.Top + 6f, camArea.Right - 6f, camArea.Top + 25f);
            dynamicHits.Add(new NotchDynamicHit(closeCamBtn, NotchControlId.CallsToggleCameraPreview));
            _dotPaint.Color = (frame.HoveredControl == NotchControlId.CallsToggleCameraPreview ? new SKColor(239, 68, 68, 220) : new SKColor(12, 16, 24, 185)).WithAlpha((byte)(220 * alphaFactor));
            canvas.DrawRoundRect(closeCamBtn, 9.5f, 9.5f, _dotPaint);
            _textPaint.Color = SKColors.White.WithAlpha((byte)(245 * alphaFactor));
            canvas.DrawText("Close", closeCamBtn.MidX, closeCamBtn.MidY + 3.5f, SKTextAlign.Center, _smallFont, _textPaint);

            return BuildModuleHitLayout(isInteractive, tabMusic, tabControls, tabNotifications, tabWidgets, paletteToggle, openSettings, dynamicHits);
        }

        // Right column: Header status + Speakers row + Microphone live VU row + Check camera pill
        float rowH = 29f;
        float rowGap = 6f;

        string headerTitle = calls.MicInUse ? calls.ActiveMicApp : "Audio & Calls";
        _textPaint.Color = frame.TextColor.WithAlpha(a);
        canvas.DrawText(
            FitTextWithEllipsis(headerTitle, _compactFont, MathF.Max(48f, body.Right - rightL - (calls.MicInUse ? 96f : 62f))),
            rightL,
            body.Top + 13f,
            SKTextAlign.Left,
            _compactFont,
            _textPaint);

        string statusWord = calls.MicInUse
            ? (calls.IsMicMuted ? "Muted" : "Live")
            : (calls.IsMicMuted ? "Muted" : (micLvl > 0.05f ? "Voice" : "Ready"));
        float statusWordW = _smallFont.MeasureText(statusWord);
        float statusTextY = body.Top + 13f;
        float dotCx = body.Right - statusWordW - 7f;
        float dotCy = body.Top + 9.2f;

        if (calls.MicInUse && !calls.IsMicMuted)
        {
            _dotPaint.Color = micCol.WithAlpha((byte)(65 * alphaFactor));
            canvas.DrawCircle(dotCx, dotCy, 4.6f, _dotPaint);
        }
        _dotPaint.Color = micCol.WithAlpha((byte)(240 * alphaFactor));
        canvas.DrawCircle(dotCx, dotCy, 2.7f, _dotPaint);

        _textPaint.Color = micCol.WithAlpha((byte)(235 * alphaFactor));
        canvas.DrawText(statusWord, body.Right, statusTextY, SKTextAlign.Right, _smallFont, _textPaint);
        if (calls.MicInUse)
        {
            canvas.DrawText(FormatTime(calls.CallElapsed), dotCx - 8f, statusTextY, SKTextAlign.Right, _smallFont, _textPaint);
        }

        float rowsTop = body.Top + 22f;
        var outRow = new SKRect(rightL, rowsTop, body.Right, rowsTop + rowH);
        var inRow = new SKRect(rightL, outRow.Bottom + rowGap, body.Right, outRow.Bottom + rowGap + rowH);
        var camRow = new SKRect(rightL, inRow.Bottom + rowGap, MathF.Min(body.Right, rightL + 158f), inRow.Bottom + rowGap + rowH);

        DrawGlassCard(canvas, outRow, 10f, isLight, alphaFactor);
        DrawGlassCard(canvas, inRow, 10f, isLight, alphaFactor);
        DrawGlassCard(canvas, camRow, 14f, isLight, alphaFactor);

        // Speakers bar fill + glowing bottom underline
        float outRatio = Math.Clamp(frame.Controls.VolumePercent / 100f, 0.06f, 1f);
        canvas.Save();
        _clipPath.Reset();
        _clipPath.AddRoundRect(outRow, 10f, 10f);
        canvas.ClipPath(_clipPath, SKClipOperation.Intersect, antialias: true);
        _dotPaint.Color = new SKColor(56, 189, 248, (byte)(52 * alphaFactor));
        canvas.DrawRect(new SKRect(outRow.Left, outRow.Top, outRow.Left + outRow.Width * outRatio, outRow.Bottom), _dotPaint);
        _dotPaint.Color = new SKColor(56, 189, 248, (byte)(215 * alphaFactor));
        canvas.DrawRect(new SKRect(outRow.Left, outRow.Bottom - 2f, outRow.Left + outRow.Width * outRatio, outRow.Bottom), _dotPaint);
        canvas.Restore();

        // LIVE Microphone VU level fill + glowing emerald underline driven by WASAPI peak metering
        float micBarRatio = calls.IsMicMuted ? 0.04f : Math.Clamp(0.05f + micLvl * 0.95f, 0.05f, 1f);
        canvas.Save();
        _clipPath.Reset();
        _clipPath.AddRoundRect(inRow, 10f, 10f);
        canvas.ClipPath(_clipPath, SKClipOperation.Intersect, antialias: true);
        _dotPaint.Color = micCol.WithAlpha((byte)((calls.IsMicMuted ? 16 : 36 + micLvl * 58f) * alphaFactor));
        canvas.DrawRect(new SKRect(inRow.Left, inRow.Top, inRow.Left + inRow.Width * micBarRatio, inRow.Bottom), _dotPaint);
        _dotPaint.Color = micCol.WithAlpha((byte)((calls.IsMicMuted ? 70 : 210) * alphaFactor));
        canvas.DrawRect(new SKRect(inRow.Left, inRow.Bottom - 2f, inRow.Left + inRow.Width * micBarRatio, inRow.Bottom), _dotPaint);
        canvas.Restore();

        var testOutBtn = new SKRect(outRow.Right - 48f, outRow.Top + 4f, outRow.Right - 4f, outRow.Bottom - 4f);
        var outCycleHit = new SKRect(outRow.Left, outRow.Top, testOutBtn.Left - 4f, outRow.Bottom);
        var testInBtn = new SKRect(inRow.Right - 48f, inRow.Top + 4f, inRow.Right - 4f, inRow.Bottom - 4f);
        var inCycleHit = new SKRect(inRow.Left, inRow.Top, testInBtn.Left - 4f, inRow.Bottom);

        dynamicHits.Add(new NotchDynamicHit(testOutBtn, NotchControlId.CallsTestAudio));
        dynamicHits.Add(new NotchDynamicHit(outCycleHit, NotchControlId.OutputDeviceCycle));
        dynamicHits.Add(new NotchDynamicHit(testInBtn, NotchControlId.CallsTestMic));
        dynamicHits.Add(new NotchDynamicHit(inCycleHit, NotchControlId.InputDeviceCycle));
        dynamicHits.Add(new NotchDynamicHit(camRow, NotchControlId.CallsToggleCameraPreview));

        DrawLucideIcon(canvas, Lucide.Headphones, outRow.Left + 14f, outRow.MidY, 13f, frame.TextColor.WithAlpha(a), 1.75f);
        _textPaint.Color = frame.TextColor.WithAlpha(a);
        canvas.DrawText(FitTextWithEllipsis(frame.Controls.OutputDeviceName, _smallMediumFont, outCycleHit.Width - 34f), outRow.Left + 26f, outRow.MidY + 3.6f, SKTextAlign.Left, _smallMediumFont, _textPaint);

        DrawGlassChip(canvas, testOutBtn, 7f, active: calls.IsTestingAudio, hovered: frame.HoveredControl == NotchControlId.CallsTestAudio, frame.AccentColor, frame.TextColor, isLight, alphaFactor);
        _textPaint.Color = (calls.IsTestingAudio && !NotchThemes.IsLightTheme(frame.AccentColor) ? SKColors.White : frame.TextColor).WithAlpha(a);
        canvas.DrawText(calls.IsTestingAudio ? "Play..." : "Test", testOutBtn.MidX, testOutBtn.MidY + 3.5f, SKTextAlign.Center, _smallFont, _textPaint);

        DrawLucideIcon(canvas, calls.IsMicMuted ? Lucide.MicOff : Lucide.Mic, inRow.Left + 14f, inRow.MidY, 13f, frame.TextColor.WithAlpha(a), 1.75f);
        _textPaint.Color = frame.TextColor.WithAlpha(a);
        canvas.DrawText(FitTextWithEllipsis(calls.InputDeviceName, _smallMediumFont, inCycleHit.Width - 34f), inRow.Left + 26f, inRow.MidY + 3.6f, SKTextAlign.Left, _smallMediumFont, _textPaint);

        DrawGlassChip(canvas, testInBtn, 7f, active: calls.IsMicTesting, hovered: frame.HoveredControl == NotchControlId.CallsTestMic, micCol, frame.TextColor, isLight, alphaFactor);
        _textPaint.Color = (calls.IsMicTesting ? SKColors.White : frame.TextColor).WithAlpha(a);
        string micTestText = calls.IsMicTesting
            ? (calls.MicTestPeakPercent > 4 ? $"{calls.MicTestPeakPercent}%" : "Speak")
            : "Test";
        canvas.DrawText(micTestText, testInBtn.MidX, testInBtn.MidY + 3.5f, SKTextAlign.Center, _smallFont, _textPaint);

        if (frame.HoveredControl == NotchControlId.CallsToggleCameraPreview)
        {
            _strokePaint.Color = frame.TextColor.WithAlpha((byte)(85 * alphaFactor));
            _strokePaint.StrokeWidth = 1f;
            canvas.DrawRoundRect(camRow, 14f, 14f, _strokePaint);
        }
        SKColor camAccent = calls.CameraInUse ? new SKColor(245, 158, 11) : frame.TextColor;
        DrawLucideIcon(canvas, Lucide.Camera, camRow.Left + 16f, camRow.MidY, 13f, camAccent.WithAlpha(a), 1.75f);
        string camLabel = calls.CameraInUse
            ? calls.ActiveCameraApp
            : (calls.HasCamera ? "Check camera" : "No camera");
        _textPaint.Color = camAccent.WithAlpha((byte)((calls.CameraInUse ? 245 : 225) * alphaFactor));
        canvas.DrawText(FitTextWithEllipsis(camLabel, _smallMediumFont, camRow.Width - 34f), camRow.Left + 30f, camRow.MidY + 3.6f, SKTextAlign.Left, _smallMediumFont, _textPaint);

        return BuildModuleHitLayout(isInteractive, tabMusic, tabControls, tabNotifications, tabWidgets, paletteToggle, openSettings, dynamicHits);
    }

    private NotchHitLayout DrawDeckTab(
        SKCanvas canvas,
        SKRect body,
        NotchRenderFrame frame,
        float alphaFactor,
        bool isInteractive,
        SKRect tabMusic,
        SKRect tabControls,
        SKRect tabNotifications,
        SKRect tabWidgets,
        SKRect paletteToggle,
        SKRect openSettings,
        List<NotchDynamicHit> dynamicHits)
    {
        bool isLight = NotchThemes.IsLightTheme(frame.BackgroundColor);
        byte a = (byte)(frame.TextColor.Alpha * alphaFactor);
        byte subA = (byte)(162 * alphaFactor);
        PcDeckState deck = frame.PcDeck;
        SKColor cyanAccent = new(76, 217, 255);

        void DrawVectorCheck(float cx, float cy, SKColor col)
        {
            _strokePaint.Color = col;
            _strokePaint.StrokeWidth = 1.65f;
            _strokePaint.StrokeCap = SKStrokeCap.Round;
            _strokePaint.StrokeJoin = SKStrokeJoin.Round;
            canvas.DrawLine(cx - 3.6f, cy + 0.3f, cx - 1.1f, cy + 2.8f, _strokePaint);
            canvas.DrawLine(cx - 1.1f, cy + 2.8f, cx + 3.8f, cy - 2.6f, _strokePaint);
        }

        void DrawVectorPower(float cx, float cy, SKColor col)
        {
            _strokePaint.Color = col;
            _strokePaint.StrokeWidth = 1.45f;
            _strokePaint.StrokeCap = SKStrokeCap.Round;
            using var p = new SKPath();
            p.AddArc(new SKRect(cx - 4.2f, cy - 4.0f, cx + 4.2f, cy + 4.4f), -52f, 284f);
            canvas.DrawPath(p, _strokePaint);
            canvas.DrawLine(cx, cy - 5.2f, cx, cy - 0.6f, _strokePaint);
        }

        void DrawVectorPhone(float cx, float cy, SKColor col)
        {
            _strokePaint.Color = col;
            _strokePaint.StrokeWidth = 1.35f;
            _strokePaint.StrokeCap = SKStrokeCap.Round;
            canvas.DrawRoundRect(new SKRect(cx - 4.0f, cy - 6.0f, cx + 4.0f, cy + 6.0f), 1.8f, 1.8f, _strokePaint);
            canvas.DrawLine(cx - 1.5f, cy + 4.1f, cx + 1.5f, cy + 4.1f, _strokePaint);
        }

        void DrawVectorClose(float cx, float cy, SKColor col)
        {
            _strokePaint.Color = col;
            _strokePaint.StrokeWidth = 1.35f;
            _strokePaint.StrokeCap = SKStrokeCap.Round;
            canvas.DrawLine(cx - 2.8f, cy - 2.8f, cx + 2.8f, cy + 2.8f, _strokePaint);
            canvas.DrawLine(cx + 2.8f, cy - 2.8f, cx - 2.8f, cy + 2.8f, _strokePaint);
        }

        void DrawSolidWhiteCta(SKRect rect, string label, bool hovered, bool withCyanRim = false, bool withCheck = false)
        {
            SKColor fill = isLight
                ? new SKColor(18, 22, 30, (byte)((hovered ? 255 : 235) * alphaFactor))
                : new SKColor(246, 248, 252, (byte)((hovered ? 255 : 242) * alphaFactor));
            SKColor ink = isLight ? SKColors.White : new SKColor(12, 14, 18);
            _dotPaint.Color = fill;
            canvas.DrawRoundRect(rect, rect.Height * 0.5f, rect.Height * 0.5f, _dotPaint);
            if (withCyanRim)
            {
                _strokePaint.Color = cyanAccent.WithAlpha((byte)((hovered ? 245 : 175) * alphaFactor));
                _strokePaint.StrokeWidth = hovered ? 1.8f : 1.3f;
                canvas.DrawRoundRect(rect, rect.Height * 0.5f, rect.Height * 0.5f, _strokePaint);
            }
            SKImageFilter? savedFilter = _textPaint.ImageFilter;
            _textPaint.ImageFilter = null;
            _textPaint.Color = ink.WithAlpha((byte)(250 * alphaFactor));
            if (withCheck)
            {
                DrawVectorCheck(rect.MidX - 18f, rect.MidY, ink.WithAlpha((byte)(250 * alphaFactor)));
                canvas.DrawText(label, rect.MidX + 7f, rect.MidY + 3.7f, SKTextAlign.Center, _smallMediumFont, _textPaint);
            }
            else
            {
                canvas.DrawText(label, rect.MidX, rect.MidY + 3.7f, SKTextAlign.Center, _smallMediumFont, _textPaint);
            }
            _textPaint.ImageFilter = savedFilter;
        }

        float DrawFirewallBannerIfNeeded(float bottomLimitY)
        {
            if (!deck.IsFirewallBlocking) return bottomLimitY;
            var fwRect = new SKRect(body.Left, bottomLimitY - 22f, MathF.Min(body.Right, body.Left + 250f), bottomLimitY);
            dynamicHits.Add(new NotchDynamicHit(fwRect, NotchControlId.DeckOpenFirewall));
            bool fwHover = frame.HoveredControl == NotchControlId.DeckOpenFirewall;
            _dotPaint.Color = new SKColor(245, 158, 11, (byte)((fwHover ? 58 : 34) * alphaFactor));
            canvas.DrawRoundRect(fwRect, 11f, 11f, _dotPaint);
            _strokePaint.Color = new SKColor(251, 191, 36, (byte)((fwHover ? 230 : 155) * alphaFactor));
            _strokePaint.StrokeWidth = 1f;
            canvas.DrawRoundRect(fwRect, 11f, 11f, _strokePaint);
            _textPaint.Color = new SKColor(253, 224, 71).WithAlpha((byte)(245 * alphaFactor));
            canvas.DrawText("Firewall blocks Public Wi-Fi \u00B7 Allow", fwRect.MidX, fwRect.MidY + 3.4f, SKTextAlign.Center, _smallFont, _textPaint);
            return fwRect.Top - 6f;
        }

        const float footerH = 28f;
        float footTop = body.Bottom - footerH;

        if (deck.PendingApproval is PcDeckPendingApproval pending)
        {
            // Signature NotchPixel Approval Prompt: "Allow this phone to control your PC?"
            _textPaint.Color = frame.TextColor.WithAlpha(a);
            canvas.DrawText("Allow this phone to control your PC?", body.Left, body.Top + 18f, SKTextAlign.Left, _headerFont, _textPaint);

            _textPaint.Color = cyanAccent.WithAlpha((byte)(235 * alphaFactor));
            canvas.DrawText(FitTextWithEllipsis($"{pending.DeviceName} \u00B7 {pending.RemoteIp}", _smallMediumFont, body.Width), body.Left, body.Top + 37f, SKTextAlign.Left, _smallMediumFont, _textPaint);

            _textPaint.Color = frame.TextColor.WithAlpha(subA);
            canvas.DrawText(FitTextWithEllipsis("It can use the mouse and keyboard and open apps.", _smallFont, body.Width), body.Left, body.Top + 57f, SKTextAlign.Left, _smallFont, _textPaint);
            canvas.DrawText("Only allow a phone you know.", body.Left, body.Top + 74f, SKTextAlign.Left, _smallFont, _textPaint);

            var allowBtn = new SKRect(body.Left, footTop, body.Left + 104f, body.Bottom);
            var onceBtn = new SKRect(allowBtn.Right + 6f, footTop, allowBtn.Right + 64f, body.Bottom);
            var denyBtn = new SKRect(onceBtn.Right + 6f, footTop, onceBtn.Right + 86f, body.Bottom);
            dynamicHits.Add(new NotchDynamicHit(allowBtn, NotchControlId.DeckApprovePairing));
            dynamicHits.Add(new NotchDynamicHit(onceBtn, NotchControlId.DeckApproveOnce));
            dynamicHits.Add(new NotchDynamicHit(denyBtn, NotchControlId.DeckDenyPairing));

            DrawSolidWhiteCta(allowBtn, "Allow & save", frame.HoveredControl == NotchControlId.DeckApprovePairing, withCyanRim: true, withCheck: false);

            DrawGlassChip(canvas, onceBtn, 14f, active: false, hovered: frame.HoveredControl == NotchControlId.DeckApproveOnce, frame.AccentColor, frame.TextColor, isLight, alphaFactor);
            _textPaint.Color = frame.TextColor.WithAlpha(a);
            canvas.DrawText("Once", onceBtn.MidX, onceBtn.MidY + 3.7f, SKTextAlign.Center, _smallMediumFont, _textPaint);

            DrawGlassChip(canvas, denyBtn, 14f, active: false, hovered: frame.HoveredControl == NotchControlId.DeckDenyPairing, new SKColor(239, 68, 68), frame.TextColor, isLight, alphaFactor);
            _textPaint.Color = frame.TextColor.WithAlpha(a);
            canvas.DrawText("\u00D7  Refuse", denyBtn.MidX, denyBtn.MidY + 3.7f, SKTextAlign.Center, _smallMediumFont, _textPaint);

            return BuildModuleHitLayout(isInteractive, tabMusic, tabControls, tabNotifications, tabWidgets, paletteToggle, openSettings, dynamicHits);
        }

        if (deck.ShowQr && !string.IsNullOrWhiteSpace(deck.PairingUrl))
        {
            // Signature NotchPixel 2-column QR split filling almost full body height
            float qrSz = MathF.Min(body.Height - 2f, MathF.Min(body.Width * 0.44f, 152f));
            var qrBox = new SKRect(body.Right - qrSz, body.MidY - qrSz * 0.5f, body.Right, body.MidY + qrSz * 0.5f);
            QrCodeEncoder.DrawOnCanvas(canvas, deck.PairingUrl, qrBox, 12f, (byte)(255 * alphaFactor), quietZone: 4);

            float leftW = MathF.Max(100f, qrBox.Left - body.Left - 14f);
            _textPaint.Color = frame.TextColor.WithAlpha(a);
            canvas.DrawText(FitTextWithEllipsis("Scan with your phone", _headerFont, leftW), body.Left, body.Top + 16f, SKTextAlign.Left, _headerFont, _textPaint);

            _textPaint.Color = frame.TextColor.WithAlpha(subA);
            canvas.DrawText(FitTextWithEllipsis("Same Wi-Fi \u00B7 Camera or PWA.", _smallFont, leftW), body.Left, body.Top + 32f, SKTextAlign.Left, _smallFont, _textPaint);

            string cleanHost = deck.ServerUrl.Replace("http://", string.Empty, StringComparison.Ordinal);
            _textPaint.Color = cyanAccent.WithAlpha((byte)(230 * alphaFactor));
            canvas.DrawText(FitTextWithEllipsis(cleanHost, _smallMediumFont, leftW), body.Left, body.Top + 47f, SKTextAlign.Left, _smallMediumFont, _textPaint);

            _textPaint.Color = frame.TextColor.WithAlpha(subA);
            canvas.DrawText("Or enter this code:", body.Left, body.Top + 65f, SKTextAlign.Left, _smallFont, _textPaint);

            string spacedCode = deck.PairingCode.Length == 6
                ? $"{deck.PairingCode[..3]}  {deck.PairingCode[3..]}"
                : deck.PairingCode;
            _textPaint.Color = frame.TextColor.WithAlpha(a);
            canvas.DrawText(spacedCode, body.Left, body.Top + 92f, SKTextAlign.Left, _bigClockFont, _textPaint);

            if (deck.IsFirewallBlocking)
            {
                var fwRect = new SKRect(body.Left, footTop - 25f, body.Left + leftW, footTop - 5f);
                dynamicHits.Add(new NotchDynamicHit(fwRect, NotchControlId.DeckOpenFirewall));
                bool fwHover = frame.HoveredControl == NotchControlId.DeckOpenFirewall;
                _dotPaint.Color = new SKColor(245, 158, 11, (byte)((fwHover ? 58 : 34) * alphaFactor));
                canvas.DrawRoundRect(fwRect, 10f, 10f, _dotPaint);
                _textPaint.Color = new SKColor(253, 224, 71).WithAlpha((byte)(245 * alphaFactor));
                canvas.DrawText(FitTextWithEllipsis("Firewall blocks Wi-Fi \u00B7 Allow", _smallFont, fwRect.Width - 10f), fwRect.MidX, fwRect.MidY + 3.2f, SKTextAlign.Center, _smallFont, _textPaint);
            }

            // Bottom-left compact action pills matching NotchPixel QR split footer
            float btnW = MathF.Min(82f, (leftW - 12f) / 3f);
            var offBtn = new SKRect(body.Left, footTop, body.Left + btnW, body.Bottom);
            var backBtn = new SKRect(offBtn.Right + 6f, footTop, offBtn.Right + 6f + btnW, body.Bottom);
            var qrTutBtn = new SKRect(backBtn.Right + 6f, footTop, backBtn.Right + 6f + btnW, body.Bottom);
            dynamicHits.Add(new NotchDynamicHit(offBtn, NotchControlId.DeckTogglePower));
            dynamicHits.Add(new NotchDynamicHit(backBtn, NotchControlId.DeckToggleQr));
            dynamicHits.Add(new NotchDynamicHit(qrTutBtn, NotchControlId.DeckToggleTutorial));

            DrawGlassChip(canvas, offBtn, 14f, active: false, hovered: frame.HoveredControl == NotchControlId.DeckTogglePower, new SKColor(239, 68, 68), frame.TextColor, isLight, alphaFactor);
            _textPaint.Color = frame.TextColor.WithAlpha(a);
            canvas.DrawText("Turn off", offBtn.MidX, offBtn.MidY + 3.6f, SKTextAlign.Center, _smallMediumFont, _textPaint);

            DrawGlassChip(canvas, backBtn, 14f, active: false, hovered: frame.HoveredControl == NotchControlId.DeckToggleQr, frame.AccentColor, frame.TextColor, isLight, alphaFactor);
            canvas.DrawText("Hide QR", backBtn.MidX, backBtn.MidY + 3.6f, SKTextAlign.Center, _smallMediumFont, _textPaint);

            DrawGlassChip(canvas, qrTutBtn, 14f, active: false, hovered: frame.HoveredControl == NotchControlId.DeckToggleTutorial, frame.AccentColor, frame.TextColor, isLight, alphaFactor);
            canvas.DrawText("Guide", qrTutBtn.MidX, qrTutBtn.MidY + 3.6f, SKTextAlign.Center, _smallMediumFont, _textPaint);

            return BuildModuleHitLayout(isInteractive, tabMusic, tabControls, tabNotifications, tabWidgets, paletteToggle, openSettings, dynamicHits);
        }

        if (deck.ShowTutorial)
        {
            _textPaint.Color = frame.TextColor.WithAlpha(a);
            canvas.DrawText("Quick Setup \u00B7 NotchPixel Deck", body.Left, body.Top + 17f, SKTextAlign.Left, _headerFont, _textPaint);
            _textPaint.Color = frame.TextColor.WithAlpha(subA);
            canvas.DrawText(FitTextWithEllipsis("1. Put PC & phone on the same Private Wi-Fi (avoid hotel AP isolation).", _smallFont, body.Width), body.Left, body.Top + 39f, SKTextAlign.Left, _smallFont, _textPaint);
            canvas.DrawText(FitTextWithEllipsis("2. Press + Add phone, scan QR (or enter 6-digit code), then click Allow.", _smallFont, body.Width), body.Left, body.Top + 56f, SKTextAlign.Left, _smallFont, _textPaint);
            canvas.DrawText(FitTextWithEllipsis("3. Add to Home Screen for full screen. Note: Windows Admin/UAC blocks input.", _smallFont, body.Width), body.Left, body.Top + 73f, SKTextAlign.Left, _smallFont, _textPaint);

            var fwLimit = DrawFirewallBannerIfNeeded(footTop - 6f);
            _ = fwLimit;
        }
        else
        {
            // Idle / Off / Connected state matching NotchPixel's clean minimal layout
            SKColor stateCol = deck.ConnectedCount > 0
                ? cyanAccent
                : (deck.IsRunning ? new SKColor(52, 211, 153) : new SKColor(148, 163, 184));
            DrawVectorPhone(body.Left + 5.5f, body.Top + 10.5f, stateCol.WithAlpha((byte)(235 * alphaFactor)));

            _textPaint.Color = frame.TextColor.WithAlpha(a);
            string title = "PC Deck";
            canvas.DrawText(title, body.Left + 16f, body.Top + 14f, SKTextAlign.Left, _compactFont, _textPaint);

            string subState = deck.ConnectedCount > 0 ? "Connected" : (deck.IsRunning ? "Ready" : "Off");
            float subX = body.Left + 16f + _compactFont.MeasureText(title) + 7f;
            float subW = _smallFont.MeasureText(subState) + 12f;
            var subPill = new SKRect(subX, body.Top + 2f, subX + subW, body.Top + 18.5f);
            _chipBgPaint.Color = stateCol.WithAlpha((byte)((deck.IsRunning ? 28 : 14) * alphaFactor));
            canvas.DrawRoundRect(subPill, 8.2f, 8.2f, _chipBgPaint);
            _textPaint.Color = (deck.IsRunning ? stateCol : frame.TextColor).WithAlpha((byte)((deck.IsRunning ? 235 : 150) * alphaFactor));
            canvas.DrawText(subState, subPill.MidX, subPill.MidY + 3.3f, SKTextAlign.Center, _smallFont, _textPaint);

            string rightBadge = deck.IsRunning && !string.IsNullOrEmpty(deck.ServerUrl)
                ? deck.ServerUrl.Replace("http://", string.Empty, StringComparison.Ordinal)
                : deck.StatusNote;
            if (!string.IsNullOrWhiteSpace(rightBadge))
            {
                string fitBadge = FitTextWithEllipsis(rightBadge, _smallFont, MathF.Max(80f, body.Width - 155f));
                float badgeW = _smallFont.MeasureText(fitBadge) + 14f;
                var badgeRect = new SKRect(body.Right - badgeW, body.Top + 1f, body.Right, body.Top + 19f);
                _chipBgPaint.Color = (isLight ? SKColors.Black : SKColors.White).WithAlpha((byte)(14 * alphaFactor));
                canvas.DrawRoundRect(badgeRect, 9f, 9f, _chipBgPaint);
                _chipBorderPaint.Color = (isLight ? SKColors.Black : SKColors.White).WithAlpha((byte)(26 * alphaFactor));
                canvas.DrawRoundRect(badgeRect, 9f, 9f, _chipBorderPaint);
                _textPaint.Color = frame.TextColor.WithAlpha((byte)(172 * alphaFactor));
                canvas.DrawText(fitBadge, badgeRect.MidX, badgeRect.MidY + 3.4f, SKTextAlign.Center, _smallFont, _textPaint);
            }

            if (deck.PairedDevices.Count > 0)
            {
                float rowY = body.Top + 28f;
                int showMax = Math.Min(2, deck.PairedDevices.Count);
                for (int i = 0; i < showMax; i++)
                {
                    PcDeckDeviceInfo dev = deck.PairedDevices[i];
                    bool isLive = deck.IsRunning && deck.ConnectedCount > 0 && string.Equals(dev.Name, deck.ConnectedDeviceName, StringComparison.OrdinalIgnoreCase);
                    var rowRect = new SKRect(body.Left, rowY, body.Right, rowY + 32f);
                    DrawGlassCard(canvas, rowRect, 10.5f, isLight, alphaFactor * 0.92f);

                    var iconBox = new SKRect(rowRect.Left + 8f, rowRect.MidY - 10f, rowRect.Left + 30f, rowRect.MidY + 10f);
                    _chipBgPaint.Color = (isLight ? SKColors.Black : SKColors.White).WithAlpha((byte)(16 * alphaFactor));
                    canvas.DrawRoundRect(iconBox, 6.5f, 6.5f, _chipBgPaint);

                    SKColor dotCol = isLive
                        ? cyanAccent
                        : (dev.IsSaved
                            ? (deck.IsRunning ? new SKColor(74, 222, 128) : new SKColor(148, 163, 184))
                            : new SKColor(245, 158, 11));
                    DrawVectorPhone(iconBox.MidX, iconBox.MidY, dotCol.WithAlpha((byte)(235 * alphaFactor)));

                    float xBtnRight = rowRect.Right - 7f;
                    var removeBtn = new SKRect(xBtnRight - 22f, rowRect.MidY - 10f, xBtnRight, rowRect.MidY + 10f);
                    dynamicHits.Add(new NotchDynamicHit(removeBtn, NotchControlId.DeckRemoveDevice, Index: i, Url: dev.Id));
                    bool remHover = frame.HoveredControl == NotchControlId.DeckRemoveDevice && frame.HoveredIndex == i;
                    DrawGlassChip(canvas, removeBtn, 7f, active: false, hovered: remHover, new SKColor(239, 68, 68), frame.TextColor, isLight, alphaFactor);
                    DrawVectorClose(removeBtn.MidX, removeBtn.MidY, frame.TextColor.WithAlpha((byte)((remHover ? 245 : 185) * alphaFactor)));

                    float statusRight = removeBtn.Left - 8f;
                    if (!dev.IsSaved)
                    {
                        var saveBtn = new SKRect(removeBtn.Left - 48f, rowRect.MidY - 10f, removeBtn.Left - 6f, rowRect.MidY + 10f);
                        dynamicHits.Add(new NotchDynamicHit(saveBtn, NotchControlId.DeckSaveDevice, Index: i, Url: dev.Id));
                        bool saveHover = frame.HoveredControl == NotchControlId.DeckSaveDevice && frame.HoveredIndex == i;
                        DrawGlassChip(canvas, saveBtn, 7f, active: false, hovered: saveHover, new SKColor(34, 197, 94), frame.TextColor, isLight, alphaFactor);
                        _textPaint.Color = new SKColor(74, 222, 128).WithAlpha((byte)(240 * alphaFactor));
                        canvas.DrawText("Save", saveBtn.MidX, saveBtn.MidY + 3.5f, SKTextAlign.Center, _smallMediumFont, _textPaint);
                        statusRight = saveBtn.Left - 8f;
                    }

                    string stText = isLive
                        ? "Connected"
                        : (!dev.IsSaved ? "Session" : (deck.IsRunning ? "Saved \u00B7 Ready" : "Saved"));
                    SKColor stCol = isLive
                        ? cyanAccent
                        : (dev.IsSaved && deck.IsRunning ? new SKColor(74, 222, 128) : frame.TextColor);
                    float pillW = _smallFont.MeasureText(stText) + 14f;
                    var stPill = new SKRect(statusRight - pillW, rowRect.MidY - 9.5f, statusRight, rowRect.MidY + 9.5f);
                    _chipBgPaint.Color = stCol.WithAlpha((byte)((isLive || (dev.IsSaved && deck.IsRunning) ? 26 : 12) * alphaFactor));
                    canvas.DrawRoundRect(stPill, 9.5f, 9.5f, _chipBgPaint);
                    _textPaint.Color = stCol.WithAlpha((byte)((isLive || (dev.IsSaved && deck.IsRunning) ? 235 : 165) * alphaFactor));
                    canvas.DrawText(stText, stPill.MidX, stPill.MidY + 3.4f, SKTextAlign.Center, _smallFont, _textPaint);

                    float maxNameW = MathF.Max(60f, stPill.Left - (iconBox.Right + 10f) - 8f);
                    _textPaint.Color = frame.TextColor.WithAlpha(a);
                    canvas.DrawText(FitTextWithEllipsis(dev.Name, _compactFont, maxNameW), iconBox.Right + 10f, rowRect.MidY + 4.2f, SKTextAlign.Left, _compactFont, _textPaint);

                    rowY += 36f;
                }
            }
            else if (!deck.IsRunning)
            {
                _textPaint.Color = frame.TextColor.WithAlpha(subA);
                canvas.DrawText("Uses local Wi-Fi only \u00B7 0% CPU and zero open ports while off.", body.Left, body.Top + 37f, SKTextAlign.Left, _smallFont, _textPaint);
                canvas.DrawText("Turn on to pair your phone with QR or a 6-digit code.", body.Left, body.Top + 54f, SKTextAlign.Left, _smallFont, _textPaint);
            }
            else
            {
                _textPaint.Color = frame.TextColor.WithAlpha(subA);
                canvas.DrawText("No phones saved yet. Click + Add phone to scan the code.", body.Left, body.Top + 37f, SKTextAlign.Left, _smallFont, _textPaint);
                canvas.DrawText("Works right in Safari or Chrome — no App Store install required.", body.Left, body.Top + 54f, SKTextAlign.Left, _smallFont, _textPaint);
            }

            DrawFirewallBannerIfNeeded(footTop - 6f);
        }

        // Bottom 3 balanced pills spanning the full Deck width cleanly
        const float footGap = 8f;
        float unitW = (body.Width - footGap * 2f) / 3.2f;
        var pwrBtn = new SKRect(body.Left, footTop, body.Left + unitW, body.Bottom);
        var qrBtn = new SKRect(pwrBtn.Right + footGap, footTop, pwrBtn.Right + footGap + unitW * 1.2f, body.Bottom);
        var tutBtn = new SKRect(qrBtn.Right + footGap, footTop, body.Right, body.Bottom);

        dynamicHits.Add(new NotchDynamicHit(pwrBtn, NotchControlId.DeckTogglePower));
        dynamicHits.Add(new NotchDynamicHit(qrBtn, NotchControlId.DeckToggleQr));
        dynamicHits.Add(new NotchDynamicHit(tutBtn, NotchControlId.DeckToggleTutorial));

        if (!deck.IsRunning)
        {
            DrawSolidWhiteCta(pwrBtn, "Turn on", frame.HoveredControl == NotchControlId.DeckTogglePower);
        }
        else
        {
            DrawGlassChip(canvas, pwrBtn, 14f, active: false, hovered: frame.HoveredControl == NotchControlId.DeckTogglePower, new SKColor(239, 68, 68), frame.TextColor, isLight, alphaFactor);
            DrawVectorPower(pwrBtn.MidX - 24f, pwrBtn.MidY, frame.TextColor.WithAlpha(a));
            _textPaint.Color = frame.TextColor.WithAlpha(a);
            canvas.DrawText("Turn off", pwrBtn.MidX + 7f, pwrBtn.MidY + 3.6f, SKTextAlign.Center, _smallMediumFont, _textPaint);
        }

        if (deck.IsRunning)
        {
            DrawSolidWhiteCta(qrBtn, "+ Add phone", frame.HoveredControl == NotchControlId.DeckToggleQr);
        }
        else
        {
            DrawGlassChip(canvas, qrBtn, 14f, active: false, hovered: frame.HoveredControl == NotchControlId.DeckToggleQr, frame.AccentColor, frame.TextColor, isLight, alphaFactor);
            _textPaint.Color = frame.TextColor.WithAlpha(subA);
            canvas.DrawText("+ Add phone", qrBtn.MidX, qrBtn.MidY + 3.6f, SKTextAlign.Center, _smallMediumFont, _textPaint);
        }

        DrawGlassChip(canvas, tutBtn, 14f, active: deck.ShowTutorial, hovered: frame.HoveredControl == NotchControlId.DeckToggleTutorial, frame.AccentColor, frame.TextColor, isLight, alphaFactor);
        _textPaint.Color = (deck.ShowTutorial && !NotchThemes.IsLightTheme(frame.AccentColor) ? SKColors.White : frame.TextColor).WithAlpha(a);
        canvas.DrawText(deck.ShowTutorial ? "Back" : "Tutorial", tutBtn.MidX, tutBtn.MidY + 3.6f, SKTextAlign.Center, _smallMediumFont, _textPaint);

        return BuildModuleHitLayout(isInteractive, tabMusic, tabControls, tabNotifications, tabWidgets, paletteToggle, openSettings, dynamicHits);
    }
}