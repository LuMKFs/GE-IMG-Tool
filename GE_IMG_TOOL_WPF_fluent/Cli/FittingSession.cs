using System.IO;
using System.Diagnostics;
using System.Drawing;
using System.Text;

namespace GE_IMG_Tool.Cli;

/// <summary>拟合进度快照。</summary>
internal sealed record FitProgress(
    int Shapes,
    int TargetShapes,
    string Phase,
    double ImprovePercent,
    double Rmse,
    int Percent,
    long ElapsedMs);

/// <summary>一次拟合的最终结果。</summary>
internal sealed class FitOutcome
{
    /// <summary>是否因超时被中止（此时图元仍已落盘，可再次 fit start 继续）。</summary>
    public bool TimedOut { get; set; }

    /// <summary>done 表示已跑到目标；initial 表示只做了初步拟合（--until initial）。</summary>
    public string Phase { get; set; } = "done";

    public int ShapeCount { get; set; }
    public int TargetShapes { get; set; }
    public double ImprovePercent { get; set; }
    public double Rmse { get; set; }
    public long ElapsedMs { get; set; }

    /// <summary>初步拟合是否已完成（引擎的 InitialFitCompleted）。</summary>
    public bool InitialFitCompleted { get; set; }

    /// <summary>是否因"改不动了"而提前收工（引擎的 Converged），而非跑到目标或超时。</summary>
    public bool Converged { get; set; }

    /// <summary>整张图没有任何可拟合的误差（空白图/全透明）。</summary>
    public bool NothingToFit { get; set; }

    /// <summary>本次实际跑过的阶段，按顺序。</summary>
    public List<string> PhasesRun { get; } = new();
}

/// <summary>
/// 无头拟合驱动：装载源图 → 应用会话参数 → 跑阶段 → 回报进度 → 落盘。
/// </summary>
/// <remarks>
/// <para>
/// <b>两阶段为什么要由外部顺序驱动，而不是在 OnCompleted 里直接续跑。</b>
/// 引擎的 <c>RunLoop</c> 在达到目标数时会置 <c>_running = false</c>，然后<b>同步</b>触发
/// <c>OnCompleted</c>，再 break 出内层循环。若在回调里直接调 <c>StartPrecisionFit</c>，
/// 它会重新把 <c>_running</c> 置真并新建 CTS——于是外层的 while 不会退出，旧循环带着
/// <b>旧 token</b> 继续跑，而新 CTS 无人持有：此后 <c>Pause()</c> 取消的是新 CTS，暂停就失效了。
/// 所以在回调里只做"记录"，续跑交给等待线程顺序发起，每个阶段都是干净的循环与 token。
/// </para>
/// <para>
/// <b>每阶段一个 TCS。</b> 第一阶段的 OnCompleted 只表示初步拟合到点（<c>InitialFitCompleted</c>），
/// 不代表整件事做完；精度阶段的完成没有专门标志位，靠"是本次调用的第几个阶段"来区分。
/// </para>
/// </remarks>
internal sealed class FittingSession
{
    /// <summary>会话目录里实时结果图的名字（界面与命令台共用；见 <c>AiActivity</c> 的说明）。</summary>
    public const string ResultFileName = Services.AiPaths.SessionResultFileName;

    /// <summary>进度回报节流间隔（毫秒）。引擎每约 10ms 回调一次，不节流会淹没输出。</summary>
    public int EmitIntervalMs { get; set; } = 250;

    /// <summary>中间结果图落盘间隔（毫秒）。比进度慢，避免为了给人看而拖慢拟合。</summary>
    private const int ResultPublishIntervalMs = 1500;

    private long _lastResultPublishMs = -ResultPublishIntervalMs;

    private readonly CliContext _ctx;
    private readonly FittingEngine _engine;
    private readonly Stopwatch _clock = new();

    private TaskCompletionSource<bool>? _phaseDone;
    private TaskCompletionSource<bool>? _loopExited;
    private Action<FitProgress>? _onProgress;
    private long _lastEmitMs;
    private string _phase = "initial";
    private int _target;

    // OnProgress 在引擎线程触发，这几个字段用于拼接进度快照
    private int _shapes;
    private double _improve;
    private double _rmse;
    private int _percent;

    public FittingSession(CliContext ctx)
    {
        _ctx = ctx;
        _engine = ctx.Engine;
    }

    /// <summary>会话里的图元数（落盘的），用于判断"是接着已有成果继续，还是从零开始"。</summary>
    public int PersistedShapeCount => _ctx.Store.LoadShapes(_ctx.Session.Name).Count;

    /// <summary>
    /// 装载：把会话的拟合参数交给引擎、载入源图、恢复已有图元。
    /// 顺序不能颠倒——<c>LoadImage</c> 依赖 <c>Settings.MaxDim</c> 决定缩放，且它会清空图元。
    /// </summary>
    /// <param name="warnOnResume">
    /// 是否提示"从已有图元继续"。拟合时该提示有用；只读观察（inspect）时是噪音。
    /// </param>
    public void Prepare(bool warnOnResume = true)
    {
        // 会话自有的参数实例直接交给引擎，advanced set 的改动就地生效
        _engine.Settings = _ctx.Session.FitSettings;

        // 随机种子：环境变量优先（命令行里给会话设置没有的地方），
        // 这样原生路径与算法核心路径可以拿同一个种子做逐字段对照。
        var seedRaw = Environment.GetEnvironmentVariable("GEIMG_LPGS_SEED");
        if (int.TryParse(seedRaw, out var seed)) _engine.Settings.Seed = seed;

        if (!_engine.HasImage)
        {
            var path = _ctx.Store.SourceFileOf(_ctx.Session.Name);
            if (!File.Exists(path))
                throw CliFailureException.NotAvailable("会话里没有源图文件，无法拟合",
                    "先回到步骤 2 执行 image add <路径>");

            try
            {
                _engine.LoadImage(path);
            }
            catch (Exception ex)
            {
                throw new CliFailureException(ExitCode.Failed, $"装载源图失败: {ex.Message}");
            }
        }

        // 已有图元则接着练（这就是界面两阶段流程在命令行里的表达）
        var persisted = _ctx.Store.LoadShapes(_ctx.Session.Name);
        if (persisted.Count > 0)
        {
            try
            {
                _engine.RebuildFromShapes(persisted);
                if (warnOnResume) _ctx.Warn($"从会话中已有的 {persisted.Count} 个图元继续拟合");
            }
            catch (Exception ex)
            {
                throw new CliFailureException(ExitCode.Failed, $"恢复已有图元失败: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// 只在指定区域内做精度拟合（区域微调的主力手段）。
    /// </summary>
    /// <remarks>
    /// 引擎在精度模式下会把候选位置**完全限制在 ROI 矩形内均匀采样**，并把图元尺寸乘以 0.4
    /// （<c>FittingEngine.RandomShape</c>）——所以这是"把预算投进这块区域用小图元精修"。
    /// <para>
    /// 注意：区域内是<b>均匀</b>采样而非按误差加权，区域框大了就会把图元撒到无关处，
    /// 所以区域要贴紧目标（方案 §7.2）。
    /// </para>
    /// </remarks>
    public FitOutcome RunRegionPrecision(Rectangle fitRoi, int timeoutSeconds, Action<FitProgress>? onProgress)
    {
        long budget = timeoutSeconds > 0 ? timeoutSeconds * 1000L : Timeout.Infinite;

        return WithSubscriptions(() =>
        {
            _engine.SetPrecisionRoi(fitRoi);
            var outcome = RunPhase(initial: false, budget);
            outcome.Phase = outcome.TimedOut ? "timed_out" : "done";
            outcome.PhasesRun.Clear();
            if (!outcome.TimedOut) outcome.PhasesRun.Add("precision");
            return outcome;
        }, onProgress);
    }

    /// <summary>
    /// 只在指定区域内删图元（回收冗余，只删不补）。
    /// </summary>
    /// <remarks>
    /// <c>OptimizeExisting</c> 是 <c>async void</c>，只能等 <c>OnOptimizeCompleted</c>；
    /// 而且它在 <c>RebuildFromShapes</c> 里会<b>清空引擎的 _precisionRoi</b>——
    /// 命令台把区域存在会话里，所以不受这个界面遗留缺陷影响（方案 §8.2）。
    /// </remarks>
    public (FitOutcome Outcome, int Removed) OptimizeRegion(Rectangle fitRoi, double ratio, int timeoutSeconds)
    {
        int before = _engine.ShapeCount;
        int budget = timeoutSeconds > 0 ? timeoutSeconds : 120;

        var outcome = WithSubscriptions(() =>
        {
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnOptimizeCompleted() => done.TrySetResult(true);

            _engine.OnOptimizeCompleted += OnOptimizeCompleted;
            try
            {
                _engine.SetPrecisionRoi(fitRoi);
                _engine.OptimizeExisting(ratio, roiOnly: true);

                if (!done.Task.Wait(TimeSpan.FromSeconds(budget)))
                    throw new CliFailureException(ExitCode.Cancelled, $"区域内优化超过 {budget} 秒仍未完成");

                // 优化走的是重建路径，循环不会另起，等一小会儿让重建收尾
                _loopExited?.Task.Wait(TimeSpan.FromSeconds(3));
            }
            finally
            {
                _engine.OnOptimizeCompleted -= OnOptimizeCompleted;
            }

            var snap = Snapshot();
            snap.Phase = "done";
            snap.PhasesRun.Clear();
            snap.PhasesRun.Add("optimize-region");
            return snap;
        }, onProgress: null);

        return (outcome, before - _engine.ShapeCount);
    }

    /// <summary>跑一次拟合并统一挂/摘引擎事件（进度与循环退出）。</summary>
    private FitOutcome WithSubscriptions(Func<FitOutcome> body, Action<FitProgress>? onProgress)
    {
        _clock.Restart();
        _onProgress = onProgress;
        _lastEmitMs = -EmitIntervalMs;
        _lastResultPublishMs = -ResultPublishIntervalMs;   // 开跑就先给界面一张，别让它空等一个间隔

        _engine.OnProgress += HandleEngineProgress;
        _engine.OnLoopExited += HandleLoopExited;
        try
        {
            return body();
        }
        finally
        {
            _engine.OnLoopExited -= HandleLoopExited;
            _engine.OnProgress -= HandleEngineProgress;
            _onProgress = null;
        }
    }

    /// <summary>
    /// 跑到收敛。<paramref name="untilFull"/> 为真时，初步拟合到点后自动接精度阶段
    /// （等价于用户点"开始"再点"自动高精度拟合"两次）。
    /// </summary>
    public FitOutcome Run(bool untilFull, int timeoutSeconds, Action<FitProgress>? onProgress)
    {
        long budgetMs = timeoutSeconds > 0 ? timeoutSeconds * 1000L : Timeout.Infinite;

        // 换核开关：GEIMG_LPGS_CORE=plugin 时，计算交给装进 lpgs\ 的算法核心；
        // 图像准备（解码/缩放/底图）与落盘仍走原路径 —— 见 LpgsFitBridge。
        if (Services.Lpgs.LpgsFitBridge.Enabled)
            return Services.Lpgs.LpgsFitBridge.Run(_engine, untilFull, budgetMs, onProgress);

        return WithSubscriptions(() =>
        {
            var outcome = RunPhase(initial: true, budgetMs);

            if (outcome.TimedOut)
            {
                outcome.Phase = "timed_out";
                return outcome;
            }

            var phases = new List<string> { outcome.Phase };

            // 只有在"初步拟合确实中途停下"且要求跑满时才进第二阶段。
            // ReserveRatio = 0 时第一阶段的完成即为整体完成（InitialFitCompleted 不会被置位）。
            if (untilFull && outcome.InitialFitCompleted)
            {
                long remaining = budgetMs == Timeout.Infinite
                    ? Timeout.Infinite
                    : Math.Max(1, budgetMs - _clock.ElapsedMilliseconds);
                outcome = RunPhase(initial: false, remaining);
                phases.Add(outcome.Phase);
            }

            outcome.Phase = DetermineFinalPhase(outcome, untilFull);

            // 阶段名要累积：RunPhase 每次都返回新对象，直接用它会把前一段的记录丢掉
            outcome.PhasesRun.Clear();
            outcome.PhasesRun.AddRange(phases);

            return outcome;
        }, onProgress);
    }

    private void HandleLoopExited() => _loopExited?.TrySetResult(true);

    /// <summary>
    /// 落到会话里的阶段名（契约见方案 §4.4 / §6）：
    /// <list type="bullet">
    /// <item><c>done</c> —— 已跑到目标，没有遗留工作；</item>
    /// <item><c>initial</c> —— 停在预留比例处（<c>--until initial</c>），还能继续；</item>
    /// <item><c>timed_out</c> —— 被 --timeout 中止，可再次 fit start 继续。</item>
    /// </list>
    /// </summary>
    private static string DetermineFinalPhase(FitOutcome outcome, bool untilFull)
    {
        // 初步拟合到点、而调用方只要求跑初步 —— 确实还有活没干完
        if (!untilFull && outcome.InitialFitCompleted) return "initial";

        return "done";
    }

    private FitOutcome RunPhase(bool initial, long budgetMs)
    {
        _phase = initial ? "initial" : "precision";
        _target = EffectiveTarget(initial);

        _phaseDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _loopExited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        // 回调里只记录，不做任何会改动引擎状态的事（见类注释的两阶段说明）
        void OnCompleted()
        {
            _target = EffectiveTarget(initial);
            _phaseDone?.TrySetResult(true);
        }

        _engine.OnCompleted += OnCompleted;
        try
        {
            try
            {
                if (initial) _engine.Start();
                else _engine.StartPrecisionFit(0);
            }
            catch (Exception ex)
            {
                throw new CliFailureException(ExitCode.Failed, $"启动拟合失败: {ex.Message}");
            }

            bool finished = _phaseDone.Task.Wait(TimeSpan.FromMilliseconds(budgetMs));
            if (!finished)
            {
                // 超时：停下但保留已有图元，调用方会把它落盘，之后可继续
                _engine.Pause();
            }

            // 关键：等拟合循环**真正退出**再返回。
            // OnCompleted 是在循环体内部触发的，之后循环还要推送进度、await Task.Delay 才结束；
            // 此时若直接启动下一阶段，两个循环会短暂并行、各自判定 _shapeCount >= maxShapes，
            // 结果图元数比目标多 1（实测复现过，见 FittingEngine.OnLoopExited 的说明）。
            _loopExited.Task.Wait(TimeSpan.FromSeconds(3));

            var outcome = Snapshot();
            outcome.TimedOut = !finished;
            outcome.Phase = _phase;
            return outcome;
        }
        finally
        {
            _engine.OnCompleted -= OnCompleted;
        }
    }

    /// <summary>
    /// 阶段的目标图元数。引擎对非精度阶段会打 (1 - ReserveRatio/100) 的折，
    /// 进度里要报的是**这个阶段真正要跑到的数**，否则会显示成"停在一半"。
    /// </summary>
    private int EffectiveTarget(bool initial)
    {
        int max = _engine.Settings.MaxShapes;
        if (!initial) return max;

        double reserve = _engine.Settings.ReserveRatio;
        return reserve > 0 ? (int)(max * (1.0 - reserve / 100.0)) : max;
    }

    private FitOutcome Snapshot()
    {
        double initial = _engine.InitialError;
        double total = _engine.TotalError;
        double improve = initial > 0 ? (1 - total / initial) * 100 : 0;
        double px = (double)_engine.ImageWidth * _engine.ImageHeight;
        double rmse = px > 0 ? Math.Sqrt(total / px) : 0;

        return new FitOutcome
        {
            ShapeCount = _engine.ShapeCount,
            TargetShapes = _engine.Settings.MaxShapes,
            ImprovePercent = improve,
            Rmse = rmse,
            ElapsedMs = _clock.ElapsedMilliseconds,
            InitialFitCompleted = _engine.InitialFitCompleted,
            Converged = _engine.Converged,
            NothingToFit = _engine.NothingToFit,
        };
    }

    private void HandleEngineProgress(Bitmap? image, int shapes, double improvePercent, double rmse, int percent)
    {
        _shapes = shapes;
        _improve = improvePercent;
        _rmse = rmse;
        _percent = percent;

        // 把当前结果图定期落到会话目录，界面右侧就能实时看到 AI 拟合出来的样子。
        // 走独立节流：进度回调可能因为无人订阅而提前返回，但图仍要更新。
        PublishLiveResult();

        var callback = _onProgress;
        if (callback == null) return;

        long now = _clock.ElapsedMilliseconds;
        if (now - _lastEmitMs < EmitIntervalMs) return;
        _lastEmitMs = now;

        callback(new FitProgress(shapes, _target, _phase, improvePercent, rmse, percent, now));
    }

    /// <summary>
    /// 把引擎当前画面写进会话目录的 <c>result.png</c>（原子写）。
    /// </summary>
    /// <remarks>
    /// 这是"AI 操作步骤可视化"的数据源之一：界面在 AI 操作期间轮询这个文件，
    /// 于是右侧预览里能直接看到拟合在长出来，而不用等人去点开图。
    /// 写失败一律忽略——它只是给人看的，任何情况下都不该打断拟合。
    /// </remarks>
    private void PublishLiveResult()
    {
        long now = _clock.ElapsedMilliseconds;
        if (now - _lastResultPublishMs < ResultPublishIntervalMs) return;
        _lastResultPublishMs = now;

        string dir = _ctx.Store.DirOf(_ctx.Session.Name);
        string target = Path.Combine(dir, ResultFileName);
        Bitmap? snapshot = null;
        try
        {
            // 必须用 RenderShapesOnly：它按 _appliedShapes 重画一遍。
            // 引擎的 _currentImage 在交替底色模式下会被周期性重建，
            // 拿它当"当前成果"会得到一张只有最近几个图元的残图（自测时踩过）。
            snapshot = _engine.RenderShapesOnly();
            if (snapshot == null) return;

            var pngTmp = target + ".tmp";
            snapshot.Save(pngTmp, System.Drawing.Imaging.ImageFormat.Png);

            // 目标文件可能被别的程序短暂占用（看图工具、或没及时释放句柄的读方）。
            // 重试几次；实在不行就留着 .tmp 下次覆盖——**不能让它把这次发布拖成永久失败**，
            // 否则界面上就是"拟合在跑、预览停在第一帧"（自测踩过）。
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(pngTmp, target, overwrite: true);
                    break;
                }
                catch (IOException) when (attempt < 3)
                {
                    Thread.Sleep(30);
                }
            }

            // 元数据：界面靠 pad 与源图尺寸把结果图摆正、并换算框选坐标
            var src = _ctx.Session.SourceImage;
            var meta = new Dictionary<string, object?>
            {
                ["shapes"] = _engine.ShapeCount,
                ["img_w"] = src?.Width ?? 0,
                ["img_h"] = src?.Height ?? 0,
                ["fit_w"] = snapshot.Width,
                ["fit_h"] = snapshot.Height,
                ["pad"] = _engine.EdgePadding,
                ["phase"] = _phase,
                ["at"] = DateTimeOffset.Now.ToString("O"),
            };
            var metaTarget = Path.Combine(dir, Services.AiPaths.SessionResultMetaName);
            var jsonTmp = metaTarget + ".tmp";
            File.WriteAllText(jsonTmp,
                System.Text.Json.JsonSerializer.Serialize(meta, AiActivity.JsonOptions),
                new UTF8Encoding(false));
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(jsonTmp, metaTarget, overwrite: true);
                    break;
                }
                catch (IOException) when (attempt < 3)
                {
                    Thread.Sleep(30);
                }
            }
        }
        catch
        {
            // 界面看不到中间图不至于让拟合失败
        }
        finally
        {
            snapshot?.Dispose();
        }
    }

    /// <summary>把引擎成果写回会话：图元序列 + 进度状态。跨命令全靠这一步。</summary>
    public void Persist(FitOutcome outcome)
    {
        // 收尾时不管节流，保证界面上留下的是最终结果而不是某一帧中间态
        _lastResultPublishMs = long.MinValue;
        PublishLiveResult();

        _ctx.Store.SaveShapes(_ctx.Session.Name, _engine.AppliedShapes);

        var f = _ctx.Session.Fitting;
        f.ShapeCount = _engine.ShapeCount;
        f.TargetShapes = _engine.Settings.MaxShapes;
        f.Phase = outcome.Phase;
        f.InitialFitCompleted = outcome.InitialFitCompleted;
        f.ImprovePercent = outcome.ImprovePercent;
        f.Rmse = outcome.Rmse;
        f.ElapsedMs = outcome.ElapsedMs;
        f.UpdatedAt = DateTimeOffset.Now.ToString("O");
    }
}
