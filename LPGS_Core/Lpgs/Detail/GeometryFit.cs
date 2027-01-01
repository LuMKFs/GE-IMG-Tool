using System.Numerics;

namespace GE_IMG_Tool.Lpgs.Detail;

internal sealed partial class DetailFitter
{
    // A damped Gauss-Newton step in local coordinates. Fit the geometry at fixed color
    // and opacity, then solve the color subproblem again and check the real objective.
    // This is also usable on a layer inside a stack, where later layers attenuate the
    // Jacobian by their transmittance and the color change is relative to the prefix.
    private ShapeData? GeometryStep(ShapeData shape, Rectangle region, Vector4[] canvas,
        Vector4[] prefix, float[]? visibility)
    {
        if (!_cone && !_area) return null;
        var footprint = new Footprint(shape, _height, _area);
        if (footprint.Area > 60000 || footprint.Area <= 0) return null;
        bool circle = shape.Type == "circle";
        int n = circle ? 3 : 5;
        Span<double> system = stackalloc double[30];
        system.Clear();
        Span<double> jacobian = stackalloc double[5];
        double cos = Math.Cos(shape.Angle), sin = Math.Sin(shape.Angle);
        double rx = circle ? shape.Radius : shape.Rx, ry = circle ? shape.Radius : shape.Ry;
        double xx = 1 / (rx * rx), yy = 1 / (ry * ry);
        var color = new Vector4(shape.R, shape.G, shape.B, 0);
        for (int y = footprint.Top; y < footprint.Bottom; y++)
        {
            var span = footprint.Row(y, _width);
            for (int x = span.Start; x < span.End; x++)
            {
                double coverage = footprint.Weight(x, y, _cone, span);
                if (coverage <= 0 || _area && coverage >= 1) continue;
                int pixel = y * _width + x;
                double alpha = shape.A * (visibility?[pixel] ?? 1);
                if (alpha < 1e-6) continue;
                double dx = x + .5 - shape.X, dy = y + .5 - shape.Y;
                double u = dx * cos + dy * sin, v = dy * cos - dx * sin;
                double nx = u * xx, ny = v * yy;
                double q = nx * u + ny * v;
                if (q < 1e-9) continue;

                // For the cone this is the exact derivative inside the support. For
                // antialiasing, approximate a partially covered pixel by a moving tangent
                // line at the radial projection of its center on the ellipse.
                double scale = _area ? 1 / Math.Sqrt(nx * nx + ny * ny) : 2;
                double radial = _area ? scale / Math.Sqrt(q) : scale;
                jacobian[0] = nx * scale;
                jacobian[1] = ny * scale;
                jacobian[2] = (circle ? q : u * nx) * radial / rx;
                jacobian[3] = v * ny * radial / ry;
                jacobian[4] = (u * ny - v * nx) * radial;
                var effect = (color - prefix[pixel]) * (float)alpha;
                var residual = _target[pixel] - canvas[pixel] - effect * (float)coverage;
                double w = _importance[pixel];
                double energy = effect.LengthSquared() * w;
                double gradient = Vector4.Dot(effect, residual) * w;
                for (int i = 0; i < n; i++)
                {
                    double h = jacobian[i] * energy;
                    for (int j = i; j < n; j++)
                        system[6 * i + j] += h * jacobian[j];
                    system[6 * i + 5] += gradient * jacobian[i];
                }
            }
        }

        // Damping keeps near-singular systems (circles, fully occluded axes) positive definite.
        // Store the upper triangle and right-hand side only.
        for (int i = 0; i < n; i++)
            system[7 * i] = 1.15 * system[7 * i] + 1e-3;
        for (int i = 0; i < n; i++)
        {
            for (int j = i + 1; j < n; j++)
            {
                double a = system[6 * i + j] / system[7 * i];
                for (int k = j; k <= 5; k++)
                    system[6 * j + k] -= a * system[6 * i + k];
            }
        }
        Span<double> delta = stackalloc double[5];
        for (int i = n - 1; i >= 0; i--)
        {
            double v = system[6 * i + 5];
            for (int j = i + 1; j < n; j++) v -= system[6 * i + j] * delta[j];
            delta[i] = v / system[7 * i];
        }
        double du = Math.Clamp(delta[0], -.3 * rx, .3 * rx);
        double dv = Math.Clamp(delta[1], -.3 * ry, .3 * ry);
        double dr = Math.Clamp(delta[2], -.3 * rx, .3 * rx);
        var proposal = shape with
        {
            X = shape.X + cos * du - sin * dv,
            Y = shape.Y + sin * du + cos * dv
        };
        if (circle) proposal.Radius += dr;
        else
        {
            proposal.Rx += dr;
            proposal.Ry += Math.Clamp(delta[3], -.3 * ry, .3 * ry);
            proposal.Angle += Math.Clamp(delta[4], -.25, .25);
        }
        Limit(proposal, region);
        return proposal;
    }
}
