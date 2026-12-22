using Singularity.Rendering;
using Vortice.Direct3D11;

namespace Singularity.BlackHole;

/// <summary>Phase 0 stub, to be replaced by 1A: an animated test pattern that shows holes, size rule, light colour and cursor.</summary>
sealed class HoleModule(App app) : IHoleModule
{
    /// <summary>Matches the cbuffer in TestPattern.hlsl.</summary>
    struct Constants
    {
        public Vector4 Hole0, Hole1; // Centre in target pixels, disk radius, 1 if present.
        public Vector4 Light;        // Linear rgb, time.
        public Vector4 Cursor;       // Position in target pixels, speed in pixels per second, 1 if inside.
    }

    Gpu? _gpu;
    ID3D11PixelShader? _shader;
    ID3D11Buffer? _constants;

    public void CreateResources(Gpu gpu)
    {
        _gpu = gpu;
        _shader = gpu.PixelShader("TestPattern.hlsl", "PSMain");
        _constants = gpu.ConstantBuffer<Constants>();
    }

    public void ReleaseResources()
    {
        _shader?.Dispose(); _constants?.Dispose();
        (_gpu, _shader, _constants) = (null, null, null);
    }

    public IHoleLayer CreateLayer(Scene scene) => new Layer(app, this, scene);

    sealed class Layer(App app, HoleModule module, Scene scene) : IHoleLayer
    {
        public void CreateResources(Gpu gpu) { }
        public void ReleaseResources() { }
        public void SurfaceChanged() { }

        public void Draw(Frame frame)
        {
            float scale = scene.RenderScale;
            Vector4 Hole(int i) => i < frame.Holes.Count ? new(frame.Holes[i].Center * scale, frame.Holes[i].DiskRadius * scale, 1) : default;
            bool wake = !frame.Paused && app.Tools.Active is not (Tool.Pen or Tool.Eraser);
            var gpu = module._gpu!;
            gpu.Update(module._constants!, new Constants
            {
                Hole0 = Hole(0), Hole1 = Hole(1),
                Light = new(frame.Settings.LightColor.ToLinear(), (float)(frame.Time % 3600)),
                Cursor = new(scene.Cursor.Position * scale, scene.Cursor.Velocity.Length() * frame.Settings.MouseEffect, scene.Cursor.Inside && wake ? 1 : 0),
            });
            gpu.Context.PSSetConstantBuffer(0, module._constants!);
            gpu.DrawFullscreen(module._shader!);
        }
    }
}
