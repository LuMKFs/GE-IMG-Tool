using System.Diagnostics;
using GE_IMG_Tool.Lpgs.Detail;
using LPGS.Abstractions;

namespace GE_IMG_Tool;

public partial class FittingEngine
{
    private DetailFitter? _detail;
    private int _searchStart;
    private readonly List<Rectangle> _searchRegions = new();
    private readonly Queue<int> _checkpoints = new();

    private int RefinementPasses => Settings.Extra.GetValueOrDefault("refine") switch
    {
        "off" => 0,
        "high" => 4,
        _ => 2
    };

    private void PrepareSearch()
    {
        Settings.ResolveKernel();
        UpdateEnabledShapeCache();
        _checkpoints.Clear();
        _searchRegions.Clear();
        _searchStart = _appliedShapes.Count;
        if (!Settings.UseDetail)
        {
            _detail = null;
            if (_searchStart == 0) ResetCanvas();
            if (_edgeDistMap == null) BuildEdgeDistanceMap();
            return;
        }
        _detail = new DetailFitter(_imgW, _imgH, _edgePadding, _originalTargetData!, Settings, _rng);
        for (int i = 0; i < _searchStart; i++) _searchRegions.Add(Rectangle.Empty);
        PlanRefinement();
        if (_appliedShapes.Count != 0) _detail.Replay(_appliedShapes);
        _initialError = _detail.InitialError;
        _totalError = _detail.Error;
    }

    private void PlanRefinement()
    {
        _checkpoints.Clear();
        int budget = Settings.MaxShapes - _searchStart;
        if (RefinementPasses > 0 && budget >= 100)
        {
            // Repair early washes before small corrections spend the remaining budget.
            _checkpoints.Enqueue(_searchStart + budget / 6);
            _checkpoints.Enqueue(_searchStart + (int)(budget * 11L / 20));
        }
    }

    private bool SearchExhausted => _enabledShapeCount == 0 || _detail?.Finished == true ||
        _consecutiveFailedTries >= (_detail == null ? ConvergeTries : 32);

    private void AdvanceSearch(CancellationToken token)
    {
        if (FitDebug) _dbgSteps++;
        ShapeData? shape;
        if (_detail == null)
        {
            shape = TryClassicShape();
        }
        else
        {
            var phase = _phases?[_phaseIdx];
            var box = _inPrecisionMode ? _precisionRoi : Rectangle.Empty;
            if (phase != null && phase.Regions.Length > 0)
            {
                double pick = _rng.NextDouble();
                foreach (var region in phase.Regions)
                {
                    pick -= Math.Clamp(region.Weight, 0, 1);
                    if (pick >= 0) continue;
                    box = region.ToPixels(_imgW, _imgH);
                    break;
                }
            }
            double scale = phase?.SizeScale ?? (_inPrecisionMode ? .62 : 1);
            if (!box.IsEmpty)
                box.Intersect(new Rectangle(0, 0, _imgW, _imgH));
            shape = _detail.Step(_shapeCount, box, scale, token);
            if (shape == null && phase != null && !box.IsEmpty && !token.IsCancellationRequested)
            {
                // An empty or exhausted region should not waste the rest of the budget.
                box = Rectangle.Empty;
                shape = _detail.Step(_shapeCount, box, 1, token);
            }
            if (shape != null) _searchRegions.Add(box);
            _totalError = _detail.Error;
        }
        if (shape == null)
        {
            _consecutiveFailedTries++;
            if (FitDebug) _dbgNull++;
            return;
        }
        _consecutiveFailedTries = 0;
        _shapeCount++;
        _appliedShapes.Add(shape);
        OnShapeAdded?.Invoke();
        if (_detail == null && Settings.UseAlternateBg && Settings.AlternateInterval > 0
            && _shapeCount % Settings.AlternateInterval == 0)
            SwitchBackground();
    }

    private bool NextRegion()
    {
        if (_phases == null || _phaseIdx + 1 >= _phases.Count) return false;
        _phaseIdx++;
        _consecutiveFailedTries = 0;
        OnPhaseChanged?.Invoke(_phases[_phaseIdx].Name);
        _errorGridDirty = true;
        return true;
    }

    // IFittingCore is synchronous. Drive it on the caller's thread without a UI timer,
    // callback waits or a concurrent snapshot of a list still being written.
    internal void FitToBudget(IProgress<FitProgress>? progress, Stopwatch clock, CancellationToken token)
    {
        PrepareSearch();
        _phases = Settings.Regions is { Count: > 0 } ? BuildPlan() : null;
        _phaseIdx = 0;
        _inPrecisionMode = false;
        _consecutiveFailedTries = 0;
        long reportedAt = -100;
        while (_shapeCount < Settings.MaxShapes && !token.IsCancellationRequested)
        {
            if (_shapeCount >= CurrentLimit())
            {
                if (NextRegion()) continue;
                // Mirror Start() followed by StartPrecisionFit(0). Earlier layers
                // are frozen when a user explicitly starts a new precision phase.
                if (_detail != null)
                {
                    RefineNow(RefinementPasses, token);
                    _searchStart = _shapeCount;
                    PlanRefinement();
                }
                _inPrecisionMode = true;
            }
            if (SearchExhausted || _detail == null && _initialError <= 0)
            {
                if (NextRegion()) continue;
                Converged = true;
                break;
            }
            if (AtCheckpoint)
            {
                RefineNow(1, token);
                _checkpoints.Dequeue();
            }
            AdvanceSearch(token);
            if (progress != null && clock.ElapsedMilliseconds - reportedAt >= 80)
                Report();
        }
        RefineNow(RefinementPasses, token);
        if (progress != null) Report();

        void Report()
        {
            reportedAt = clock.ElapsedMilliseconds;
            progress!.Report(new FitProgress(_shapeCount, Settings.MaxShapes, Rmse, Improvement, reportedAt));
        }
    }

    public double Rmse => Math.Sqrt(Math.Max(0, _totalError) / Math.Max(1, _imgW * _imgH * 3.0));
    public double Improvement => _initialError > 0 ? 100 * (1 - _totalError / _initialError) : 0;

    private bool AtCheckpoint => _checkpoints.TryPeek(out int count) && _shapeCount >= count;

    private void RefineNow(int passes, CancellationToken token)
    {
        if (_detail == null || passes == 0 || _shapeCount <= _searchStart || token.IsCancellationRequested) return;
        var result = _detail.Refine(_appliedShapes.ToArray(), _searchStart, passes, _searchRegions.ToArray(), token);
        AcceptRefinement(result);
    }

    private async Task RefineAsync(int passes, CancellationToken token)
    {
        if (_detail is not { } detail || passes == 0 || _shapeCount <= _searchStart) return;
        var shapes = _appliedShapes.Select(CloneShape).ToArray();
        var regions = _searchRegions.ToArray();
        int start = _searchStart;
        var result = await Task.Run(() => detail.Refine(shapes, start, passes, regions, token), token);
        token.ThrowIfCancellationRequested();
        if (detail == _detail) AcceptRefinement(result);
    }

    private void AcceptRefinement(ShapeData[] result)
    {
        for (int i = _searchStart; i < result.Length; i++) _appliedShapes[i] = result[i];
        _detail!.Replay(_appliedShapes);
        _totalError = _detail.Error;
    }

    private void RefreshPreview()
    {
        if (_currentImage == null || _currentData == null) return;
        _detail?.CopyPixels(_currentData);
        BytesToBitmap(_currentData, _currentImage);
        if (_detail != null) _errorGridDirty = true;
    }
}
