using System.Numerics;

namespace GE_IMG_Tool.Lpgs.Detail;

/// <summary>
/// A fixed-budget painter. For a transparent source the first three channels are RGB
/// on 50% gray. The fourth is -sqrt(3)/2 times the remaining transmittance in bytes.
/// Squared distance in this space equals mean RGB SSD on black and white backgrounds.
/// Source-over is a linear interpolation in all four channels.
/// </summary>
internal sealed partial class DetailFitter
{
    private readonly LayerRaster _raster;
    private readonly int _width, _height;
    private readonly bool _dual, _cone, _area;
    private readonly FittingSettings _settings;
    private readonly Random _random;
    private readonly Vector4 _background;
    private readonly Vector4[] _target, _canvas;
    private readonly float[] _importance;
    private readonly ResidualSampler _sampler;
    private readonly double _contentArea;
    private readonly string[] _kinds;

    public double InitialError { get; }
    public double Error { get; private set; }
    public bool Finished => _sampler.Total < 1e-4 || _kinds.Length == 0;

    public DetailFitter(int width, int height, int padding, byte[] source, FittingSettings settings, Random random)
    {
        _width = width;
        _height = height;
        _settings = settings;
        _random = random;
        _raster = new LayerRaster(width, height, padding, settings);
        _dual = _raster.Dual;
        _area = _raster.Area;
        _cone = _raster.Cone;
        _background = _raster.Background;
        var kinds = new List<string>();
        if (settings.EnableCircle) kinds.Add("circle");
        if (settings.EnableEllipse) kinds.Add("ellipse");
        if (settings.EnableLine) kinds.Add("line");
        _kinds = kinds.ToArray();
        int length = width * height;
        _target = new Vector4[length];
        _canvas = new Vector4[length];
        _importance = new float[length];
        _sampler = new ResidualSampler(width, height);
        for (int i = 0; i < length; i++)
        {
            _target[i] = _raster.Target(source, i, out float opacity);
            _contentArea += opacity;
            _canvas[i] = _background;
            InitialError += _raster.PixelError(_target[i], _background);
        }
        Error = InitialError;
        BuildImportance();
        RefreshLoss(_sampler, _canvas);
    }

    private void BuildImportance()
    {
        // Distinguish fine contours from low-frequency gradients. Normalizing the response
        // prevents a few high-contrast edges from monopolizing the budget.
        for (int y = 0; y < _height; y++)
        {
            for (int x = 0; x < _width; x++)
            {
                int i = y * _width + x;
                Vector4 center = _target[i];
                Vector4 left = _target[x == 0 ? i : i - 1];
                Vector4 right = _target[x + 1 == _width ? i : i + 1];
                Vector4 up = _target[y == 0 ? i : i - _width];
                Vector4 down = _target[y + 1 == _height ? i : i + _width];
                float edge = MathF.Sqrt(Vector4.DistanceSquared(left, right) + Vector4.DistanceSquared(up, down));
                float detail = (center * 4 - left - right - up - down).Length();
                // Strong edges already attract many proposals via squared residual.
                // Boost intermediate contrast so pale line work and shading still compete.
                float contrast = edge + detail;
                float weight = 1 + (.5f * edge + .85f * detail) / (contrast + 80)
                    + 3.5f * contrast / (30 + contrast) * 90 / (90 + contrast);
                // Painting outside an alpha silhouette cannot be undone by adding more strokes.
                if (_dual && center.W == LayerRaster.ClearDepth)
                    weight *= _settings.EdgeAwareMode ? 180 : 35;
                _importance[i] = weight;
            }
        }
    }

    private void RefreshLoss(ResidualSampler sampler, Vector4[] canvas)
    {
        for (int y = 0; y < _height; y++)
        {
            for (int x = 0; x < _width; x++)
            {
                int i = y * _width + x;
                sampler.Set(x, y, SamplingLoss(i, canvas));
            }
        }
        sampler.Refresh(0, 0, _width, _height);
    }

    private float SamplingLoss(int i, Vector4[] canvas)
    {
        // Completely clear pixels constrain strokes but cannot be fixed by adding more paint.
        if (_target[i].W == LayerRaster.ClearDepth) return 0;
        return Vector4.DistanceSquared(_target[i], canvas[i]) * _importance[i];
    }

    private double Estimate(ShapeData shape, bool approximate)
    {
        var footprint = new Footprint(shape, _height, _area);
        var fit = new ColorFit();
        int step = approximate ? Math.Max(1, (int)Math.Sqrt(footprint.Area / 480)) : 1;
        int rowStep = Math.Min(step, Math.Max(1, (footprint.Bottom - footprint.Top) / 8));
        for (int row = footprint.Top; row < footprint.Bottom; row += rowStep)
        {
            int rows = Math.Min(rowStep, footprint.Bottom - row);
            int y = row + rows / 2;
            var span = footprint.Row(y, _width);
            int start = span.Start, end = span.End;
            for (int col = start; col < end; col += step)
            {
                int columns = Math.Min(step, end - col);
                int x = col + columns / 2;
                double coverage = footprint.Weight(x, y, _cone, span);
                if (coverage <= 0) continue;
                int i = y * _width + x;
                fit.Add(_canvas[i], _target[i] - _canvas[i], coverage, _importance[i] * rows * columns);
            }
        }
        return fit.Solve(shape);
    }

    private double Paint(ShapeData shape, bool commit, bool updateSampler)
    {
        var footprint = new Footprint(shape, _height, _area);
        double lossChange = 0, rawChange = 0;
        int left = _width, right = 0;
        for (int y = footprint.Top; y < footprint.Bottom; y++)
        {
            var span = footprint.Row(y, _width);
            int start = span.Start, end = span.End;
            left = Math.Min(left, start);
            right = Math.Max(right, end);
            for (int x = start; x < end; x++)
            {
                double coverage = footprint.Weight(x, y, _cone, span);
                if (coverage <= 0) continue;
                int i = y * _width + x;
                Vector4 pixel = _raster.Blend(_canvas[i], shape, shape.A * coverage);
                float loss = Vector4.DistanceSquared(_target[i], pixel);
                double change = (double)loss - Vector4.DistanceSquared(_target[i], _canvas[i]);
                lossChange += _importance[i] * change;
                rawChange += _dual ? change : _raster.PixelError(_target[i], pixel) - _raster.PixelError(_target[i], _canvas[i]);
                if (!commit) continue;
                _canvas[i] = pixel;
                if (updateSampler) _sampler.Set(x, y, SamplingLoss(i, _canvas));
            }
        }
        if (commit)
        {
            Error = Math.Max(0, Error + rawChange);
            if (updateSampler) _sampler.Refresh(left, footprint.Top, right, footprint.Bottom);
        }
        return -lossChange;
    }

    public void Replay(IReadOnlyList<ShapeData> shapes)
    {
        Array.Fill(_canvas, _background);
        Error = InitialError;
        foreach (var shape in shapes) Paint(shape, true, false);
        RefreshLoss(_sampler, _canvas);
    }

    public void CopyPixels(byte[] destination) => _raster.CopyPixels(_canvas, destination);
}
