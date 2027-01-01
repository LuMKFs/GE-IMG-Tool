using System.Numerics;
using System.Runtime.CompilerServices;

namespace GE_IMG_Tool.Lpgs.Detail;

/// <summary>
/// Weighted least squares for a single layer. A stroke adds a*g*(s-c) to the canvas c.
/// The fourth channel represents remaining transmittance, so s.W is always zero.
/// </summary>
internal struct ColorFit
{
    private double _norm, _cc, _cd;
    private double _cr, _cg, _cb, _dr, _dg, _db;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Add(Vector4 current, Vector4 residual, double coverage, double importance)
    {
        double w = importance * coverage;
        double wg = w * coverage;
        _norm += wg;
        _cr += wg * current.X;
        _cg += wg * current.Y;
        _cb += wg * current.Z;
        _dr += w * residual.X;
        _dg += w * residual.Y;
        _db += w * residual.Z;
        _cc += wg * Vector4.Dot(current, current);
        _cd += w * Vector4.Dot(current, residual);
    }

    public readonly double Solve(ShapeData stroke)
    {
        if (_norm < 1e-10) return 0;
        double inv = 1 / _norm;
        double cr = _cr * inv, cg = _cg * inv, cb = _cb * inv;
        double dr = _dr * inv, dg = _dg * inv, db = _db * inv;
        double linear = (cr * dr + cg * dg + cb * db) - _cd * inv;
        double quadratic = Math.Max(0, _cc * inv - (cr * cr + cg * cg + cb * cb));

        // At opacity a, the unconstrained premultiplied color is a*c + d.
        // A clipped channel adds (a*m + d)^2 to the loss until it enters [0, 255*a].
        // Starting at the free optimum, each active-set update can only release bounds.
        const double minAlpha = 1.0 / 255;
        double alpha = quadratic > 1e-7 ? Math.Clamp(linear / quadratic, minAlpha, 1) : 1;
        for (int pass = 0; pass < 4 && alpha < 1; pass++)
        {
            double numerator = linear, denominator = quadratic;
            AddBound(cr, dr, alpha, ref numerator, ref denominator);
            AddBound(cg, dg, alpha, ref numerator, ref denominator);
            AddBound(cb, db, alpha, ref numerator, ref denominator);
            if (denominator <= 1e-9) break;
            double next = Math.Clamp(numerator / denominator, minAlpha, 1);
            if (next <= alpha + 1e-10) break;
            alpha = next;
        }

        alpha = Math.Round(alpha * 255) / 255;
        int r = Math.Clamp((int)Math.Round(cr + dr / alpha), 0, 255);
        int g = Math.Clamp((int)Math.Round(cg + dg / alpha), 0, 255);
        int b = Math.Clamp((int)Math.Round(cb + db / alpha), 0, 255);
        stroke.R = r;
        stroke.G = g;
        stroke.B = b;
        stroke.A = alpha;
        double dot = r * _dr + g * _dg + b * _db - _cd;
        double energy = _cc + _norm * (r * r + g * g + b * b) - 2 * (r * _cr + g * _cg + b * _cb);
        return alpha * (2 * dot - alpha * energy);
    }

    private static void AddBound(double c, double d, double alpha, ref double numerator, ref double denominator)
    {
        double slope = d < 0 ? c : c - 255;
        if (Math.Abs(d) <= Math.Abs(slope) * alpha) return;
        numerator -= slope * d;
        denominator += slope * slope;
    }
}
