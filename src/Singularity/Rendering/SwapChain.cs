using SharpGen.Runtime;
using Vortice.Direct3D11;
using Vortice.DirectComposition;
using Vortice.DXGI;
using static Vortice.DirectComposition.DComp;

namespace Singularity.Rendering;

/// <summary>How frames reach a window. Auto tries them in this order and moves on only when a call fails, so a path that "works" but shows black needs --present.</summary>
public enum PresentPath { Auto, Flip, DComp, Blt }

/// <summary>The swap chain of one scene's window. Render thread only.</summary>
sealed class SwapChain : IDisposable
{
    readonly Gpu _gpu;
    readonly IDXGISwapChain1 _chain;
    readonly List<IDisposable> _composition = [];

    public nint Hwnd { get; }
    public SceneTarget Target { get; private set; }

    public static SwapChain Create(Gpu gpu, Scene scene, PresentPath path)
    {
        if (path != PresentPath.Auto) return new(gpu, scene, path);
        foreach (var candidate in new[] { PresentPath.Flip, PresentPath.DComp })
        {
            try { return new(gpu, scene, candidate); }
            catch (SharpGenException e) { Log.Write($"Presentation path {candidate} failed: {e.Message}"); }
        }
        return new(gpu, scene, PresentPath.Blt);
    }

    SwapChain(Gpu gpu, Scene scene, PresentPath path)
    {
        (_gpu, Hwnd) = (gpu, scene.Window.Hwnd);
        using var dxgi = gpu.Device.QueryInterface<IDXGIDevice1>();
        using var adapter = dxgi.GetAdapter();
        using var factory = adapter.GetParent<IDXGIFactory2>();
        var description = new SwapChainDescription1((uint)scene.Width, (uint)scene.Height, Format.B8G8R8A8_UNorm, false, Usage.RenderTargetOutput,
            path == PresentPath.Blt ? 1u : 2u, Scaling.Stretch,
            path switch { PresentPath.Blt => SwapEffect.Discard, PresentPath.DComp => SwapEffect.FlipSequential, _ => SwapEffect.FlipDiscard },
            AlphaMode.Ignore);
        try
        {
            if (path == PresentPath.DComp)
            {
                _chain = factory.CreateSwapChainForComposition(gpu.Device, description);
                var device = Keep(DCompositionCreateDevice<IDCompositionDevice>(dxgi));
                device.CreateTargetForHwnd(Hwnd, true, out IDCompositionTarget? target).CheckError();
                Keep(target!);
                var visual = Keep(device.CreateVisual());
                visual.SetContent(_chain).CheckError();
                target!.SetRoot(visual).CheckError();
                device.Commit().CheckError();
            }
            else
            {
                _chain = factory.CreateSwapChainForHwnd(gpu.Device, Hwnd, description);
                factory.MakeWindowAssociation(Hwnd, WindowAssociationFlags.IgnoreAll);
            }
            Target = CreateTarget(scene);
        }
        catch { Dispose(); throw; }
        Log.Write($"{scene.Display.Name}: swap chain {path}, {scene.Width}x{scene.Height}, window 0x{Hwnd:X}, adapter {adapter.Description.Description}");
    }

    T Keep<T>(T item) where T : IDisposable { _composition.Add(item); return item; }

    SceneTarget CreateTarget(Scene scene)
    {
        using var buffer = _chain.GetBuffer<ID3D11Texture2D>(0);
        return new(_gpu, buffer, scene);
    }

    public void Resize(Scene scene)
    {
        if (scene.Width == Target.Width && scene.Height == Target.Height) return;
        Target.Dispose();
        _chain.ResizeBuffers(0, (uint)scene.Width, (uint)scene.Height).CheckError();
        Target = CreateTarget(scene);
    }

    /// <summary>
    /// Interval 0 without the tearing flag: the compositor shows the newest frame at its next refresh, and pacing is the frame
    /// loop's job. DoNotWait makes a full queue return WasStillDrawing, so one display never holds up another.
    /// </summary>
    public Result Present() => _chain.Present(0, PresentFlags.DoNotWait);

    public void Dispose()
    {
        Target?.Dispose();
        for (int i = _composition.Count - 1; i >= 0; i--) _composition[i].Dispose();
        _chain?.Dispose();
        _gpu.Context.Flush(); // A window can have only one flip-model swap chain, and the old one lingers until this.
    }
}
