using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using SkiaSharp;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Foundation;
using Windows.Graphics.Effects;
using Windows.UI.Composition;
using Windows.UI.Composition.Desktop;
using WinRT;

namespace MyNotch.Rendering;

/// <summary>
/// Hosts a Windows.UI.Composition visual tree on a raw Win32 HWND:
///   [0] Untinted HostBackdropBrush (masked pixel-for-pixel to SkiaSharp notch path)
///   [1] Subtle Liquid Glass edge-refraction rim (masked to inner ~8px bevel)
///   [2] Existing SkiaSharp IDXGISwapChain1 UI surface
/// Uses pure-C# IGraphicsEffectD2D1Interop effect graphs so zero UWP/Win2D native CRT DLLs are required.
/// </summary>
public sealed partial class CompositionGlassHost : IDisposable
{
    private readonly ID3D11Device _d3dDevice;
    private readonly ID3D11DeviceContext _d3dContext;
    private readonly nint _dispatcherQueueController;
    private readonly Compositor _compositor;
    private readonly DesktopWindowTarget _target;
    private readonly ContainerVisual _rootVisual;

    private readonly SpriteVisual _glassVisual;
    private readonly SpriteVisual _rimVisual;
    private readonly SpriteVisual _uiVisual;

    private readonly CompositionBackdropBrush _hostBackdrop;
    private readonly CompositionEffectBrush _glassEffectBrush;
    private readonly CompositionEffectBrush _rimEffectBrush;

    private readonly IDXGISwapChain1 _maskSwapChain;
    private readonly IDXGISwapChain1 _rimMaskSwapChain;
    private readonly CompositionMaskBrush _glassMaskBrush;
    private readonly CompositionMaskBrush _rimMaskBrush;

    private SKBitmap _maskBitmap;
    private SKBitmap _rimMaskBitmap;
    private readonly SKPaint _maskFillPaint = new() { IsAntialias = true, Style = SKPaintStyle.Fill, Color = SKColors.White };
    private readonly SKPaint _rimMaskPaint = new() { IsAntialias = true, Style = SKPaintStyle.Stroke, Color = SKColors.White, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round };
    private readonly SKMaskFilter _rimBlurFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 1.6f);

    private int _pixelWidth;
    private int _pixelHeight;
    private (float Left, float Top, float W, float H, float R, float F, float Dpi, bool IsNotch, bool EdgeRefract)? _lastMaskKey;
    private float _lastBlurPx = -1f;
    private SKRectI _prevMaskClearBounds;
    private bool _disposed;

    public CompositionGlassHost(
        nint hwnd,
        ID3D11Device d3dDevice,
        ID3D11DeviceContext d3dContext,
        IDXGISwapChain1 uiSwapChain,
        int pixelWidth,
        int pixelHeight)
    {
        _d3dDevice = d3dDevice;
        _d3dContext = d3dContext;
        _pixelWidth = Math.Max(1, pixelWidth);
        _pixelHeight = Math.Max(1, pixelHeight);

        _dispatcherQueueController = EnsureDispatcherQueue();

        var margins = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
        _ = DwmExtendFrameIntoClientArea(hwnd, ref margins);
        int useHostBackdrop = 1;
        _ = DwmSetWindowAttribute(hwnd, DWMWA_USE_HOSTBACKDROPBRUSH, ref useHostBackdrop, sizeof(int));

        _compositor = new Compositor();
        _target = CreateDesktopWindowTarget(_compositor, hwnd, isTopmost: true);

        _rootVisual = _compositor.CreateContainerVisual();
        _rootVisual.Size = new Vector2(_pixelWidth, _pixelHeight);
        _target.Root = _rootVisual;

        _hostBackdrop = _compositor.CreateHostBackdropBrush();

        // 1. Keep the sampled backdrop untinted so the main pane and rim share the same source.
        var glassEffect = new D2DSaturationEffect
        {
            Name = "GlassSat",
            Saturation = 1.35f,
            Source = new D2DGaussianBlurEffect
            {
                Name = "GlassBlur",
                BlurAmount = 3.5f,
                HardBorder = true,
                Source = new CompositionEffectSourceParameter("Backdrop")
            }
        };

        using var glassFactory = CreateEffectFactory(glassEffect, new[] { "GlassBlur.BlurAmount" });
        _glassEffectBrush = glassFactory.CreateBrush();
        _glassEffectBrush.SetSourceParameter("Backdrop", _hostBackdrop);

        // 2. Curved-edge Liquid Glass rim: crisp jewelled bevel highlight
        // (DWM HostBackdropBrush cannot be passed into Transform2DEffect)
        var rimEffect = new D2DSaturationEffect
        {
            Saturation = 1.88f,
            Source = new D2DGaussianBlurEffect
            {
                BlurAmount = 0.85f,
                HardBorder = true,
                Source = new CompositionEffectSourceParameter("Backdrop")
            }
        };

        using var rimFactory = CreateEffectFactory(rimEffect, Array.Empty<string>());
        _rimEffectBrush = rimFactory.CreateBrush();
        _rimEffectBrush.SetSourceParameter("Backdrop", _hostBackdrop);

        // 3. Alpha-mask swapchains + bind all 3 visual layers
        _maskSwapChain = CreateMaskSwapChain(_d3dDevice, _pixelWidth, _pixelHeight);
        _rimMaskSwapChain = CreateMaskSwapChain(_d3dDevice, _pixelWidth, _pixelHeight);
        _maskBitmap = CreateBitmap(_pixelWidth, _pixelHeight);
        _rimMaskBitmap = CreateBitmap(_pixelWidth, _pixelHeight);

        _glassMaskBrush = _compositor.CreateMaskBrush();
        _glassMaskBrush.Source = _glassEffectBrush;
        _glassMaskBrush.Mask = CreateSurfaceBrush(_compositor, _maskSwapChain);

        _rimMaskBrush = _compositor.CreateMaskBrush();
        _rimMaskBrush.Source = _rimEffectBrush;
        _rimMaskBrush.Mask = CreateSurfaceBrush(_compositor, _rimMaskSwapChain);

        _glassVisual = _compositor.CreateSpriteVisual();
        _glassVisual.Size = new Vector2(_pixelWidth, _pixelHeight);
        _glassVisual.Brush = _glassMaskBrush;

        _rimVisual = _compositor.CreateSpriteVisual();
        _rimVisual.Size = new Vector2(_pixelWidth, _pixelHeight);
        _rimVisual.Brush = _rimMaskBrush;

        _uiVisual = _compositor.CreateSpriteVisual();
        _uiVisual.Size = new Vector2(_pixelWidth, _pixelHeight);
        _uiVisual.Brush = CreateSurfaceBrush(_compositor, uiSwapChain);

        _rootVisual.Children.InsertAtTop(_glassVisual);
        _rootVisual.Children.InsertAtTop(_rimVisual);
        _rootVisual.Children.InsertAtTop(_uiVisual);
    }

    public void Resize(int pixelWidth, int pixelHeight)
    {
        int w = Math.Max(1, pixelWidth);
        int h = Math.Max(1, pixelHeight);
        if (w == _pixelWidth && h == _pixelHeight) return;

        _pixelWidth = w;
        _pixelHeight = h;

        _maskSwapChain.ResizeBuffers(2, (uint)w, (uint)h, Format.B8G8R8A8_UNorm, SwapChainFlags.None);
        _rimMaskSwapChain.ResizeBuffers(2, (uint)w, (uint)h, Format.B8G8R8A8_UNorm, SwapChainFlags.None);

        _maskBitmap.Dispose();
        _rimMaskBitmap.Dispose();
        _maskBitmap = CreateBitmap(w, h);
        _rimMaskBitmap = CreateBitmap(w, h);

        var size = new Vector2(w, h);
        _rootVisual.Size = size;
        _glassVisual.Size = size;
        _rimVisual.Size = size;
        _uiVisual.Size = size;
        _lastMaskKey = null;
        _prevMaskClearBounds = SKRectI.Empty;
    }

    public void UpdateGlass(
        bool enabled,
        bool enableEdgeRefraction,
        float blurPx,
        float layerOpacity,
        SKPath pillPath,
        SKPath borderPath,
        SKRect logicalRect,
        float cornerRadius,
        float filletRadius,
        float dpiScale,
        bool isNotch)
    {
        float clampedOpacity = Math.Clamp(layerOpacity, 0f, 1f);
        bool showGlass = enabled && clampedOpacity > 0.01f;
        if (!showGlass)
        {
            _glassVisual.IsVisible = false;
            _rimVisual.IsVisible = false;
            return;
        }

        _glassVisual.Opacity = clampedOpacity;
        // Fade the razor-edge refraction gently at heavy blurs so it never sharpens over frosted glass
        _rimVisual.Opacity = clampedOpacity * Math.Clamp(0.72f - (blurPx * 0.012f), 0.28f, 0.68f);

        float targetBlur = Math.Clamp(blurPx, 0.8f, 34f);
        if (MathF.Abs(targetBlur - _lastBlurPx) >= 0.05f)
        {
            _lastBlurPx = targetBlur;
            _glassEffectBrush.Properties.InsertScalar("GlassBlur.BlurAmount", targetBlur);
        }

        var key = (logicalRect.Left, logicalRect.Top, logicalRect.Width, logicalRect.Height, cornerRadius, filletRadius, dpiScale, isNotch, enableEdgeRefraction);
        if (_lastMaskKey != key)
        {
            _lastMaskKey = key;

            float clearBleed = 20f + filletRadius * 1.4f;
            var curClearPhys = new SKRectI(
                Math.Max(0, (int)MathF.Floor((logicalRect.Left - clearBleed) * dpiScale)),
                Math.Max(0, (int)MathF.Floor(MathF.Max(0f, logicalRect.Top - 16f) * dpiScale)),
                Math.Min(_pixelWidth, (int)MathF.Ceiling((logicalRect.Right + clearBleed) * dpiScale)),
                Math.Min(_pixelHeight, (int)MathF.Ceiling((logicalRect.Bottom + 20f) * dpiScale)));
            bool fullClear = _prevMaskClearBounds.IsEmpty;
            SKRect clearClip = fullClear
                ? default
                : ToRect(SKRectI.Union(_prevMaskClearBounds, curClearPhys));
            _prevMaskClearBounds = curClearPhys;

            using (var c = new SKCanvas(_maskBitmap))
            {
                if (fullClear)
                {
                    c.Clear(SKColors.Transparent);
                }
                else
                {
                    c.Save();
                    c.ClipRect(clearClip);
                    c.Clear(SKColors.Transparent);
                    c.Restore();
                }
                c.Scale(dpiScale, dpiScale);
                c.DrawPath(pillPath, _maskFillPaint);
                c.Flush();
            }
            UploadAndPresent(_maskSwapChain, _maskBitmap);

            if (enableEdgeRefraction)
            {
                _rimMaskPaint.StrokeWidth = 9f; // clipped to pillPath -> ~4.5px inner curved glass bevel
                _rimMaskPaint.MaskFilter = _rimBlurFilter;

                using (var c = new SKCanvas(_rimMaskBitmap))
                {
                    if (fullClear)
                    {
                        c.Clear(SKColors.Transparent);
                    }
                    else
                    {
                        c.Save();
                        c.ClipRect(clearClip);
                        c.Clear(SKColors.Transparent);
                        c.Restore();
                    }
                    c.Scale(dpiScale, dpiScale);
                    c.ClipPath(pillPath, SKClipOperation.Intersect, antialias: true);
                    c.DrawPath(isNotch ? borderPath : pillPath, _rimMaskPaint);
                    c.Flush();
                }
                _rimMaskPaint.MaskFilter = null;
                UploadAndPresent(_rimMaskSwapChain, _rimMaskBitmap);
            }
        }

        _glassVisual.IsVisible = true;
        _rimVisual.IsVisible = enableEdgeRefraction;
    }

    private static SKRect ToRect(SKRectI r) => new(r.Left, r.Top, r.Right, r.Bottom);

    private void UploadAndPresent(IDXGISwapChain1 swapChain, SKBitmap bitmap)
    {
        using var backBuffer = swapChain.GetBuffer<ID3D11Texture2D>(0);
        _d3dContext.UpdateSubresource(backBuffer, 0, null, bitmap.GetPixels(), (uint)bitmap.RowBytes, 0);
        swapChain.Present(0, PresentFlags.None);
    }

    private static IDXGISwapChain1 CreateMaskSwapChain(ID3D11Device device, int w, int h)
    {
        using var dxgiDevice = device.QueryInterface<IDXGIDevice>();
        using var adapter = dxgiDevice.GetAdapter();
        using var factory = adapter.GetParent<IDXGIFactory2>();
        return factory.CreateSwapChainForComposition(device, new SwapChainDescription1
        {
            Width = (uint)w,
            Height = (uint)h,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            BufferUsage = Usage.RenderTargetOutput,
            BufferCount = 2,
            Scaling = Scaling.Stretch,
            SwapEffect = SwapEffect.FlipSequential,
            AlphaMode = AlphaMode.Premultiplied
        });
    }

    private static CompositionSurfaceBrush CreateSurfaceBrush(Compositor compositor, IDXGISwapChain1 swapChain)
    {
        ICompositionSurface surface = CreateSurfaceForSwapChain(compositor, swapChain.NativePointer);
        var brush = compositor.CreateSurfaceBrush(surface);
        brush.Stretch = CompositionStretch.None;
        return brush;
    }

    private static SKBitmap CreateBitmap(int w, int h) =>
        new(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));

    // --- Pure-C# Direct2D Composition Effect Interop (Windows.Graphics.Effects.Interop) ---

    private static readonly StrategyBasedComWrappers EffectComWrappers = new();
    private static readonly Guid IidGraphicsEffect = typeof(IGraphicsEffect).GUID;
    private static readonly Guid IidGraphicsEffectSource = typeof(IGraphicsEffectSource).GUID;
    private static readonly Guid IidPropertyValue = new("4BD682DD-7554-40E9-9A9B-82654EDE7E62");

    private enum GraphicsEffectPropertyMapping : uint
    {
        Unknown = 0,
        Direct = 1,
        VectorX = 2,
        VectorY = 3,
        VectorZ = 4,
        VectorW = 5,
        RectToVector4 = 6,
        RadiansToDegrees = 7,
        ColorMatrixAlphaMode = 8,
        ColorToVector3 = 9,
        ColorToVector4 = 10
    }

    private CompositionEffectFactory CreateEffectFactory(D2DEffectBase effect, IEnumerable<string> animatableProperties)
    {
        nint unk = EffectComWrappers.GetOrCreateComInterfaceForObject(effect, CreateComInterfaceFlags.None);
        nint pEff = 0;
        try
        {
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unk, in IidGraphicsEffect, out pEff));
            IGraphicsEffect proxy = MarshalInterface<IGraphicsEffect>.FromAbi(pEff);
            return _compositor.CreateEffectFactory(proxy, animatableProperties);
        }
        finally
        {
            if (pEff != 0) Marshal.Release(pEff);
            Marshal.Release(unk);
        }
    }

    [GeneratedComInterface]
    [Guid("AF86E2E0-B12D-4C6A-9C5A-D7AA65101E90")]
    internal partial interface IInspectableAbi
    {
        [PreserveSig]
        int GetIids(out uint iidCount, out nint iids);

        [PreserveSig]
        int GetRuntimeClassName(out nint className);

        [PreserveSig]
        int GetTrustLevel(out int trustLevel);
    }

    [GeneratedComInterface]
    [Guid("2D8F9DDC-4339-4EB9-9216-F9DEB75658A2")]
    internal partial interface IGraphicsEffectSourceAbi : IInspectableAbi
    {
    }

    [GeneratedComInterface]
    [Guid("CB51C0CE-8FE6-4636-B202-861FAA07D8F3")]
    internal partial interface IGraphicsEffectAbi : IInspectableAbi
    {
        [PreserveSig]
        int get_Name(out nint name);

        [PreserveSig]
        int put_Name(nint name);
    }

    [GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
    [Guid("2FC57384-A068-44D7-A331-30982FCF7177")]
    internal partial interface IGraphicsEffectD2D1Interop
    {
        [PreserveSig]
        int GetEffectId(out Guid id);

        [PreserveSig]
        int GetNamedPropertyMapping(string name, out uint index, out uint mapping);

        [PreserveSig]
        int GetPropertyCount(out uint count);

        [PreserveSig]
        int GetProperty(uint index, out nint value);

        [PreserveSig]
        int GetSource(uint index, out nint source);

        [PreserveSig]
        int GetSourceCount(out uint count);
    }

    [GeneratedComClass]
    private abstract partial class D2DEffectBase : IGraphicsEffectAbi, IGraphicsEffectSourceAbi, IGraphicsEffectD2D1Interop
    {
        public string Name { get; set; } = string.Empty;

        protected abstract Guid EffectId { get; }
        protected abstract uint PropertyCount { get; }
        protected abstract uint SourceCount { get; }

        protected virtual void MapNamedProperty(string name, out uint index, out GraphicsEffectPropertyMapping mapping)
        {
            index = 0;
            mapping = GraphicsEffectPropertyMapping.Unknown;
        }

        protected virtual object GetPropertyCore(uint index) => throw new ArgumentOutOfRangeException(nameof(index));
        protected virtual object GetSourceCore(uint index) => throw new ArgumentOutOfRangeException(nameof(index));

        int IInspectableAbi.GetIids(out uint iidCount, out nint iids)
        {
            iidCount = 0;
            iids = 0;
            return 0;
        }

        int IInspectableAbi.GetRuntimeClassName(out nint className)
        {
            className = MarshalString.FromManaged(GetType().FullName ?? "MyNotch.Effect");
            return 0;
        }

        int IInspectableAbi.GetTrustLevel(out int trustLevel)
        {
            trustLevel = 0; // BaseTrust
            return 0;
        }

        int IGraphicsEffectAbi.get_Name(out nint name)
        {
            name = MarshalString.FromManaged(Name);
            return 0;
        }

        int IGraphicsEffectAbi.put_Name(nint name)
        {
            Name = MarshalString.FromAbi(name);
            return 0;
        }

        int IGraphicsEffectD2D1Interop.GetEffectId(out Guid id)
        {
            id = EffectId;
            return 0;
        }

        int IGraphicsEffectD2D1Interop.GetNamedPropertyMapping(string name, out uint index, out uint mapping)
        {
            MapNamedProperty(name, out index, out GraphicsEffectPropertyMapping typed);
            mapping = (uint)typed;
            return typed == GraphicsEffectPropertyMapping.Unknown ? unchecked((int)0x80070057) : 0;
        }

        int IGraphicsEffectD2D1Interop.GetPropertyCount(out uint count)
        {
            count = PropertyCount;
            return 0;
        }

        int IGraphicsEffectD2D1Interop.GetProperty(uint index, out nint value)
        {
            object prop = GetPropertyCore(index);
            nint insp = MarshalInspectable<object>.FromManaged(prop);
            try
            {
                Marshal.ThrowExceptionForHR(Marshal.QueryInterface(insp, in IidPropertyValue, out value));
            }
            finally
            {
                Marshal.Release(insp);
            }
            return 0;
        }

        int IGraphicsEffectD2D1Interop.GetSource(uint index, out nint source)
        {
            object src = GetSourceCore(index);
            if (src is D2DEffectBase childEffect)
            {
                nint unk = EffectComWrappers.GetOrCreateComInterfaceForObject(childEffect, CreateComInterfaceFlags.None);
                try
                {
                    Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unk, in IidGraphicsEffectSource, out source));
                }
                finally
                {
                    Marshal.Release(unk);
                }
                return 0;
            }

            nint winrtPtr = ((IWinRTObject)src).NativeObject.ThisPtr;
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(winrtPtr, in IidGraphicsEffectSource, out source));
            return 0;
        }

        int IGraphicsEffectD2D1Interop.GetSourceCount(out uint count)
        {
            count = SourceCount;
            return 0;
        }
    }

    [GeneratedComClass]
    private sealed partial class D2DGaussianBlurEffect : D2DEffectBase
    {
        private static readonly Guid Clsid = new("1FEB6D69-2FE6-4AC9-8C58-1D7F93E7A6A5");
        public object? Source { get; set; }
        public float BlurAmount { get; set; } = 3f;
        public bool HardBorder { get; set; }

        protected override Guid EffectId => Clsid;
        protected override uint PropertyCount => 3;
        protected override uint SourceCount => 1;

        protected override void MapNamedProperty(string name, out uint index, out GraphicsEffectPropertyMapping mapping)
        {
            if (name == nameof(BlurAmount))
            {
                index = 0; // D2D1_GAUSSIANBLUR_PROP_STANDARD_DEVIATION
                mapping = GraphicsEffectPropertyMapping.Direct;
                return;
            }
            base.MapNamedProperty(name, out index, out mapping);
        }

        protected override object GetPropertyCore(uint index) => index switch
        {
            0 => PropertyValue.CreateSingle(BlurAmount),
            1 => PropertyValue.CreateUInt32(1), // D2D1_GAUSSIANBLUR_OPTIMIZATION_BALANCED
            2 => PropertyValue.CreateUInt32(HardBorder ? 1u : 0u), // D2D1_BORDER_MODE_HARD / SOFT
            _ => throw new ArgumentOutOfRangeException(nameof(index))
        };

        protected override object GetSourceCore(uint index) =>
            index == 0 ? (Source ?? throw new InvalidOperationException("GaussianBlur Source not set")) : throw new ArgumentOutOfRangeException(nameof(index));
    }

    [GeneratedComClass]
    private sealed partial class D2DSaturationEffect : D2DEffectBase
    {
        private static readonly Guid Clsid = new("5CB2D9CF-327D-459F-A0CE-40C0B2086BF7");
        public object? Source { get; set; }
        public float Saturation { get; set; } = 0.5f;

        protected override Guid EffectId => Clsid;
        protected override uint PropertyCount => 1;
        protected override uint SourceCount => 1;

        protected override object GetPropertyCore(uint index) => index == 0
            ? PropertyValue.CreateSingle(Saturation)
            : throw new ArgumentOutOfRangeException(nameof(index));

        protected override object GetSourceCore(uint index) =>
            index == 0 ? (Source ?? throw new InvalidOperationException("Saturation Source not set")) : throw new ArgumentOutOfRangeException(nameof(index));
    }

    [GeneratedComClass]
    private sealed partial class D2DTransform2DEffect : D2DEffectBase
    {
        private static readonly Guid Clsid = new("6AA97485-6354-4CFC-908C-E4A74F62C96C");
        public object? Source { get; set; }
        public Matrix3x2 TransformMatrix { get; set; } = Matrix3x2.Identity;

        protected override Guid EffectId => Clsid;
        protected override uint PropertyCount => 4;
        protected override uint SourceCount => 1;

        protected override void MapNamedProperty(string name, out uint index, out GraphicsEffectPropertyMapping mapping)
        {
            if (name == nameof(TransformMatrix))
            {
                index = 2; // D2D1_2DAFFINETRANSFORM_PROP_TRANSFORM_MATRIX
                mapping = GraphicsEffectPropertyMapping.Direct;
                return;
            }
            base.MapNamedProperty(name, out index, out mapping);
        }

        protected override object GetPropertyCore(uint index) => index switch
        {
            0 => PropertyValue.CreateUInt32(1), // Linear interpolation
            1 => PropertyValue.CreateUInt32(0), // Soft border
            2 => PropertyValue.CreateSingleArray(new[]
            {
                TransformMatrix.M11, TransformMatrix.M12,
                TransformMatrix.M21, TransformMatrix.M22,
                TransformMatrix.M31, TransformMatrix.M32
            }),
            3 => PropertyValue.CreateSingle(0f), // D2D1_2DAFFINETRANSFORM_PROP_SHARPNESS
            _ => throw new ArgumentOutOfRangeException(nameof(index))
        };

        protected override object GetSourceCore(uint index) =>
            index == 0 ? (Source ?? throw new InvalidOperationException("Transform2D Source not set")) : throw new ArgumentOutOfRangeException(nameof(index));
    }

    // --- .NET 10 CsWinRT / COM Interop ---

    private static nint EnsureDispatcherQueue()
    {
        if (Windows.System.DispatcherQueue.GetForCurrentThread() is not null)
        {
            return 0;
        }

        var options = new DispatcherQueueOptions
        {
            dwSize = Marshal.SizeOf<DispatcherQueueOptions>(),
            threadType = 2,    // DQTYPE_THREAD_CURRENT
            apartmentType = 0  // DQTAT_COM_NONE (WPF UI thread is already STA)
        };
        Marshal.ThrowExceptionForHR(CreateDispatcherQueueController(options, out nint controller));
        return controller;
    }

    private static unsafe DesktopWindowTarget CreateDesktopWindowTarget(Compositor compositor, nint hwnd, bool isTopmost)
    {
        Guid iid = new("29E691FA-4567-4DCA-B319-D0F207EB6807"); // ICompositorDesktopInterop
        nint thisPtr = ((IWinRTObject)(object)compositor).NativeObject.ThisPtr;
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(thisPtr, in iid, out nint interopPtr));
        try
        {
            var vtbl = *(nint**)interopPtr;
            var fn = (delegate* unmanaged[Stdcall]<nint, nint, int, out nint, int>)vtbl[3];
            Marshal.ThrowExceptionForHR(fn(interopPtr, hwnd, isTopmost ? 1 : 0, out nint targetPtr));
            try
            {
                return MarshalInterface<DesktopWindowTarget>.FromAbi(targetPtr);
            }
            finally
            {
                Marshal.Release(targetPtr);
            }
        }
        finally
        {
            Marshal.Release(interopPtr);
        }
    }

    private static unsafe ICompositionSurface CreateSurfaceForSwapChain(Compositor compositor, nint swapChainPtr)
    {
        Guid iid = new("25297D5C-3AD4-4C9C-B5CF-E36A38512330"); // ICompositorInterop
        nint thisPtr = ((IWinRTObject)(object)compositor).NativeObject.ThisPtr;
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(thisPtr, in iid, out nint interopPtr));
        try
        {
            var vtbl = *(nint**)interopPtr;
            var fn = (delegate* unmanaged[Stdcall]<nint, nint, out nint, int>)vtbl[4];
            Marshal.ThrowExceptionForHR(fn(interopPtr, swapChainPtr, out nint surfacePtr));
            try
            {
                return MarshalInterface<ICompositionSurface>.FromAbi(surfacePtr);
            }
            finally
            {
                Marshal.Release(surfacePtr);
            }
        }
        finally
        {
            Marshal.Release(interopPtr);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _rimBlurFilter.Dispose();
        _rimMaskPaint.Dispose();
        _maskFillPaint.Dispose();
        _rimMaskBitmap.Dispose();
        _maskBitmap.Dispose();
        _rimMaskSwapChain.Dispose();
        _maskSwapChain.Dispose();
        _rimMaskBrush.Dispose();
        _glassMaskBrush.Dispose();
        _rimEffectBrush.Dispose();
        _glassEffectBrush.Dispose();
        _hostBackdrop.Dispose();
        _uiVisual.Dispose();
        _rimVisual.Dispose();
        _glassVisual.Dispose();
        _rootVisual.Dispose();
        _target.Dispose();
        _compositor.Dispose();
        if (_dispatcherQueueController != 0)
        {
            Marshal.Release(_dispatcherQueueController);
        }
    }

    private const uint DWMWA_USE_HOSTBACKDROPBRUSH = 17;

    [StructLayout(LayoutKind.Sequential)]
    private struct MARGINS
    {
        public int Left;
        public int Right;
        public int Top;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DispatcherQueueOptions
    {
        public int dwSize;
        public int threadType;
        public int apartmentType;
    }

    [DllImport("CoreMessaging.dll")]
    private static extern int CreateDispatcherQueueController(DispatcherQueueOptions options, out nint dispatcherQueueController);

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(nint hwnd, ref MARGINS margins);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, uint attribute, ref int value, int size);
}
