using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Vortice.D3DCompiler;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DirectWrite;
using Vortice.DXGI;
using FeatureLevel = Vortice.Direct3D.FeatureLevel;
using Filter = Vortice.Direct3D11.Filter;
using static Vortice.Direct2D1.D2D1;
using static Vortice.Direct3D11.D3D11;
using static Vortice.DirectWrite.DWrite;

namespace Singularity.Rendering;

/// <summary>
/// The Direct3D 11 device with Direct2D on top of it. Render thread only. Replaced as a whole when the device is lost, so
/// modules take it from CreateResources and drop it in ReleaseResources.
/// </summary>
public sealed partial class Gpu : IDisposable
{
    public ID3D11Device Device { get; }
    public ID3D11DeviceContext Context { get; }
    public ID2D1Factory1 D2DFactory { get; }
    /// <summary>Draws in physical pixels. Between BeginDraw and EndDraw only while a module's draw method for it runs.</summary>
    public ID2D1DeviceContext D2D { get; }
    public IDWriteFactory DWrite { get; }
    /// <summary>What the hole module draws into: its own reduced-size texture, or the back buffer directly. Valid during IHoleLayer.Draw.</summary>
    public ID3D11RenderTargetView Target => _target ?? throw new InvalidOperationException("No target outside a frame.");

    readonly ID2D1Device _d2dDevice;
    readonly ID3D11VertexShader _fullscreen;
    readonly ID3D11PixelShader _upsample;
    readonly ID3D11SamplerState _linear;
    ID3D11RenderTargetView? _target;

    public Gpu()
    {
        // BGRA support is what lets Direct2D share the device.
        D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport, [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0], out ID3D11Device? device).CheckError();
        Device = device!;
        Context = Device.ImmediateContext;
        using var dxgi = Device.QueryInterface<IDXGIDevice1>();
        D2DFactory = D2D1CreateFactory<ID2D1Factory1>();
        _d2dDevice = D2DFactory.CreateDevice(dxgi);
        D2D = _d2dDevice.CreateDeviceContext(DeviceContextOptions.None);
        // ClearType needs an opaque, unmoving background, which falling objects and fading toolbars are not.
        D2D.TextAntialiasMode = Vortice.Direct2D1.TextAntialiasMode.Grayscale;
        DWrite = DWriteCreateFactory<IDWriteFactory>();
        _fullscreen = VertexShader("Fullscreen.hlsl", "VSMain");
        _upsample = PixelShader("Fullscreen.hlsl", "PSUpsample");
        _linear = Device.CreateSamplerState(new SamplerDescription(Filter.MinMagMipLinear, TextureAddressMode.Clamp));
    }

    // ----- For modules

    public ID3D11VertexShader VertexShader(string file, string entry) => Device.CreateVertexShader(Compile(file, entry, "vs_5_0").Span);
    public ID3D11PixelShader PixelShader(string file, string entry) => Device.CreatePixelShader(Compile(file, entry, "ps_5_0").Span);
    public ID3D11ComputeShader ComputeShader(string file, string entry) => Device.CreateComputeShader(Compile(file, entry, "cs_5_0").Span);

    /// <summary>A constant buffer for one T. T must follow HLSL packing: 16-byte rows that no vector crosses.</summary>
    public ID3D11Buffer ConstantBuffer<T>() where T : unmanaged => Device.CreateBuffer((uint)(Unsafe.SizeOf<T>() + 15 & ~15), BindFlags.ConstantBuffer);
    public void Update<T>(ID3D11Buffer buffer, in T value) where T : unmanaged
    {
        Span<byte> data = stackalloc byte[Unsafe.SizeOf<T>() + 15 & ~15];
        System.Runtime.InteropServices.MemoryMarshal.Write(data, value);
        Context.UpdateSubresource(data, buffer);
    }

    /// <summary>Covers the bound render target with one triangle. Output: SV_Position in pixels, TEXCOORD0 as 0..1 uv. Set the viewport for your own targets.</summary>
    public void DrawFullscreen(ID3D11PixelShader shader)
    {
        Context.IASetInputLayout(null);
        Context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        Context.VSSetShader(_fullscreen);
        Context.PSSetShader(shader);
        Context.Draw(3, 0);
    }

    static ReadOnlyMemory<byte> Compile(string file, string entry, string profile)
    {
        var result = Compiler.Compile(Source(file), entry, file, profile, out Blob? code, out Blob? errors);
        using (errors)
        using (code)
        {
            if (result.Failure) throw new InvalidOperationException($"{file} {entry}: {errors?.AsString() ?? result.Description}");
            return code!.AsBytes();
        }
    }

    static string Source(string file)
    {
        using var stream = typeof(Gpu).Assembly.GetManifestResourceStream(file) ?? throw new FileNotFoundException($"No embedded shader {file}.");
        using var reader = new StreamReader(stream);
        return IncludeLine().Replace(reader.ReadToEnd(), m => $"#line 1 \"{m.Groups[1].Value}\"\n{Source(m.Groups[1].Value)}\n#line 1 \"{file} after {m.Groups[1].Value}\"");
    }

    [GeneratedRegex("""^\s*#include\s+"([^"]+)".*$""", RegexOptions.Multiline)]
    private static partial Regex IncludeLine();

    // ----- For the frame loop

    internal void Draw(SceneTarget target, Frame frame)
    {
        var scene = frame.Scene;
        _target = target.HoleView ?? target.BackView;
        Context.OMSetRenderTargets(_target);
        Context.RSSetViewport(0, 0, target.HoleWidth, target.HoleHeight);
        scene.Hole.Draw(frame);
        Context.ClearState();
        _target = null;
        if (target.HoleView is not null)
        {
            Context.OMSetRenderTargets(target.BackView);
            Context.RSSetViewport(0, 0, target.Width, target.Height);
            Context.PSSetShaderResource(0, target.HoleSource!);
            Context.PSSetSampler(0, _linear);
            DrawFullscreen(_upsample);
            Context.ClearState();
        }
        D2D.Target = target.Bitmap;
        D2D.BeginDraw();
        D2D.Transform = Matrix3x2.Identity;
        scene.Objects.DrawObjects(frame);
        scene.Objects.DrawStrokes(frame);
        scene.Interface.Draw(frame);
        D2D.EndDraw().CheckError();
        D2D.Target = null;
    }

    public void Dispose()
    {
        _linear.Dispose(); _upsample.Dispose(); _fullscreen.Dispose();
        DWrite.Dispose(); D2D.Dispose(); _d2dDevice.Dispose(); D2DFactory.Dispose();
        Context.Dispose(); Device.Dispose();
    }
}

/// <summary>Views of one scene's back buffer, plus a smaller texture for the hole layer if the pixel budget asks for one.</summary>
sealed class SceneTarget : IDisposable
{
    readonly Gpu _gpu;
    public int Width { get; }
    public int Height { get; }
    public int HoleWidth { get; }
    public int HoleHeight { get; }
    public ID3D11RenderTargetView BackView { get; }
    public ID2D1Bitmap1 Bitmap { get; }
    public ID3D11RenderTargetView? HoleView { get; }
    public ID3D11ShaderResourceView? HoleSource { get; }

    public SceneTarget(Gpu gpu, ID3D11Texture2D texture, Scene scene)
    {
        (_gpu, Width, Height, HoleWidth, HoleHeight) = (gpu, scene.Width, scene.Height, scene.RenderWidth, scene.RenderHeight);
        BackView = gpu.Device.CreateRenderTargetView(texture);
        using var surface = texture.QueryInterface<IDXGISurface>();
        Bitmap = gpu.D2D.CreateBitmapFromDxgiSurface(surface, new BitmapProperties1(new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Ignore), 96, 96, BitmapOptions.Target | BitmapOptions.CannotDraw));
        if (HoleWidth == Width && HoleHeight == Height) return;
        using var hole = gpu.Device.CreateTexture2D(new Texture2DDescription(Format.B8G8R8A8_UNorm, (uint)HoleWidth, (uint)HoleHeight, 1, 1, BindFlags.RenderTarget | BindFlags.ShaderResource));
        HoleView = gpu.Device.CreateRenderTargetView(hole);
        HoleSource = gpu.Device.CreateShaderResourceView(hole);
    }

    public void Dispose()
    {
        _gpu.D2D.Target = null;
        _gpu.Context.ClearState();
        Bitmap.Dispose(); BackView.Dispose(); HoleView?.Dispose(); HoleSource?.Dispose();
        _gpu.Context.Flush(); // Views are only destroyed once the context is flushed, and a swap chain resize needs them gone.
    }
}