namespace GE_IMG_Tool.Lpgs.Detail;

/// <summary>Two-level sampling: a sum tree of tiles, then the actual errors inside the chosen tile.</summary>
internal sealed class ResidualSampler
{
    private const int TileSize = 8;
    private readonly int _width, _height, _columns, _leaves;
    private readonly double[] _sums;
    private readonly float[] _loss;

    public ResidualSampler(int width, int height)
    {
        _width = width;
        _height = height;
        _columns = (width + TileSize - 1) / TileSize;
        int cells = _columns * ((height + TileSize - 1) / TileSize);
        _leaves = 1;
        while (_leaves < cells) _leaves *= 2;
        _sums = new double[2 * _leaves];
        _loss = new float[width * height];
    }

    public double Total => _sums[1];

    public void Set(int x, int y, float loss)
    {
        int pixel = y * _width + x;
        int cell = _leaves + (y / TileSize) * _columns + x / TileSize;
        _sums[cell] += (double)loss - _loss[pixel];
        _loss[pixel] = loss;
    }

    public void Refresh(int left, int top, int right, int bottom)
    {
        if (left >= right || top >= bottom || _leaves == 1) return;
        for (int row = top / TileSize; row <= (bottom - 1) / TileSize; row++)
        {
            int offset = _leaves + row * _columns;
            int lo = offset + left / TileSize, hi = offset + (right - 1) / TileSize;
            while (lo > 1)
            {
                lo >>= 1;
                hi >>= 1;
                for (int i = lo; i <= hi; i++)
                    _sums[i] = _sums[2 * i] + _sums[2 * i + 1];
            }
        }
    }

    public int Sample(Random random)
    {
        double value = random.NextDouble() * Total;
        int node = 1;
        while (node < _leaves)
        {
            node *= 2;
            if (value < _sums[node]) continue;
            value -= _sums[node++];
        }
        int tile = node - _leaves;
        int left = tile % _columns * TileSize, top = tile / _columns * TileSize;
        int right = Math.Min(_width, left + TileSize), bottom = Math.Min(_height, top + TileSize);
        int last = Math.Min(top * _width + left, _loss.Length - 1);
        for (int y = top; y < bottom; y++)
        {
            for (int x = left; x < right; x++)
            {
                int i = y * _width + x;
                if (_loss[i] <= 0) continue;
                last = i;
                value -= _loss[i];
                if (value < 0) return i;
            }
        }
        return last;
    }

    public int SampleRegion(Random random, Rectangle area)
    {
        int best = 0;
        float highest = -1;
        for (int i = 0; i < 6; i++)
        {
            int pixel = random.Next(area.Top, area.Bottom) * _width + random.Next(area.Left, area.Right);
            if (_loss[pixel] <= highest) continue;
            best = pixel;
            highest = _loss[pixel];
        }
        return best;
    }
}
