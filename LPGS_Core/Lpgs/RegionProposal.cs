using GE_IMG_Tool.Lpgs.Detail;

namespace GE_IMG_Tool;

/// <summary>A proposed replacement stack. The caller can inspect a copy before committing.</summary>
public sealed class RegionProposal
{
    internal WeakReference<byte[]> Source { get; }
    internal ShapeData[] Before { get; }
    internal ShapeData[] After { get; }
    public int Count => After.Length;
    public int Reassigned { get; }
    public Rectangle Region { get; }

    internal RegionProposal(byte[] source, ShapeData[] before, ShapeData[] after, int replaced, Rectangle area)
    {
        Source = new(source);
        Before = before;
        After = after;
        Reassigned = replaced;
        Region = area;
    }

    /// <summary>Returns independent shapes in painter order. The last Reassigned centers are in Region.</summary>
    public ShapeData[] CopyShapes() => After.Select(s => s with { }).ToArray();
}

public partial class FittingEngine
{
    /// <summary>
    /// Transfer part of an existing budget to the selected detail. No engine or history edits
    /// until TryApplyRegionProposal succeeds. Call from the thread that owns the document.
    /// A transparent, exhausted or empty selection can return null.
    /// </summary>
    public Task<RegionProposal?> ProposeRegionAsync(Rectangle region, double share = .05,
        CancellationToken cancellationToken = default)
    {
        if (!double.IsFinite(share) || share <= 0 || share > .25)
            throw new ArgumentOutOfRangeException(nameof(share), "Expected a fraction in (0, 0.25].");
        if (_running) throw new InvalidOperationException("Finish the current operation first.");
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<RegionProposal?>(cancellationToken);
        var source = _originalTargetData;
        int w = _imgW, h = _imgH, pad = _edgePadding;
        var canvas = new Rectangle(0, 0, w, h);
        if (source == null || _targetImage == null || _appliedShapes.Count < 2 ||
            region.Width < 1 || region.Height < 1 || region.X < 0 || region.Y < 0 ||
            region.Width > w - region.X || region.Height > h - region.Y || region == canvas)
            return Task.FromResult<RegionProposal?>(null);

        var settings = Settings.Copy();
        settings.ResolveKernel();
        if (!settings.UseDetail)
            throw new InvalidOperationException("Select the detail strategy before region reassignment.");
        var before = _appliedShapes.Select(CloneShape).ToArray();
        int passes = RefinementPasses;
        return Task.Run<RegionProposal?>(() =>
        {
            var token = cancellationToken;
            var raster = new LayerRaster(w, h, pad, settings);
            bool visible = false;
            for (int y = region.Top; y < region.Bottom && !visible; y++)
            {
                token.ThrowIfCancellationRequested();
                for (int x = region.Left; x < region.Right; x++)
                {
                    raster.Target(source, y * w + x, out float alpha);
                    if (alpha > 0) { visible = true; break; }
                }
            }
            if (!visible) return null;
            var kept = new LayerPruning(w, h, pad, source, settings, token)
                .Reduce(before.ToList(), share, region, protectInside: true);
            int start = kept.Count;
            if (start == before.Length) return null;
            token.ThrowIfCancellationRequested();

            // A private canvas and RNG keep discarded proposals from perturbing the next fit.
            var detail = new DetailFitter(w, h, pad, source, settings,
                new Random(settings.Seed ?? 20261020));
            detail.Replay(kept);
            int failures = 0;
            while (kept.Count < before.Length)
            {
                token.ThrowIfCancellationRequested();
                var shape = detail.Step(kept.Count, region, .58, token);
                token.ThrowIfCancellationRequested();
                if (shape == null)
                {
                    if (detail.Finished || ++failures >= 16) return null;
                    continue;
                }
                failures = 0;
                kept.Add(shape);
            }
            var after = kept.ToArray();
            if (passes > 0)
            {
                var constraints = new Rectangle[kept.Count];
                Array.Fill(constraints, region, start, kept.Count - start);
                after = detail.Refine(after, start, passes, constraints, token);
            }
            token.ThrowIfCancellationRequested();
            return new RegionProposal(source, before, after, after.Length - start, region);
        }, cancellationToken);
    }

    /// <summary>Commit as a single undoable operation, rejecting stale proposals.</summary>
    public bool TryApplyRegionProposal(RegionProposal proposal)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        if (_running || _targetImage == null || !proposal.Source.TryGetTarget(out var source)
            || source != _originalTargetData || !_appliedShapes.SequenceEqual(proposal.Before))
            return false;
        ImportFit(proposal.CopyShapes().ToList(), initialFitCompleted: false, converged: false);
        _precisionRoi = proposal.Region;
        return true;
    }
}
