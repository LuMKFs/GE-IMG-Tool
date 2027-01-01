using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using GE_IMG_Tool.Lpgs.Detail;

namespace GE_IMG_Tool;

public record ShapeData
{
    public string Type = "circle";
    public double X, Y, Radius, Rx, Ry, Angle;
    public int R, G, B;
    public double A;
}

internal struct EvalResult
{
    public ShapeData Shape;
    public double NewTotalSSD;
    public double Improvement;
}

public partial class FittingEngine : IDisposable
{
    private Bitmap? _targetImage;
    private Bitmap? _currentImage;
    private byte[]? _targetData;
    private byte[]? _currentData;
    private int _imgW, _imgH;
    private double _totalError;
    private double _initialError;
    private int _shapeCount;
    private bool _running;
    private CancellationTokenSource? _cts;
    private readonly List<ShapeData> _appliedShapes = new();
    private readonly List<HistoryState> _history = new();
    private int _historyCursor = -1;
    private Random _rng = new();

    // MaxDim 语义：>0 时最长边限制为该值；0 时使用原始分辨率（受 MAX_DIM_HARD 硬上限保护，防超大图内存溢出）
    private const int MAX_DIM_HARD = 4096;
    private int _errorGridSize = 16;
    private double[]? _errorGrid;
    private int _errorGridW, _errorGridH;
    private bool _errorGridDirty = true;

    // ── 拟合诊断计数（GEIMG_FIT_DEBUG=1 时在循环退出时打到 stderr）──
    // 存在的理由：透明底模式在稀疏内容上慢得反常，而"同一配置两次跑"的墙钟波动很大
    // （实测 145 vs 105 个图元），靠时间猜瓶颈不可靠。这几个数能直接分辨
    // "在算"还是"在空转"——空转是被固定帧延迟放大出来的（见 RunLoop）。
    /// <summary>连续这么多次尝试都没有增益就判定收敛（见 RunLoop）。</summary>
    private const int ConvergeTries = 2000;

    private int _consecutiveFailedTries;

    /// <summary>本次拟合是否因"改不动了"而提前收工（而非跑到目标或超时）。</summary>
    public bool Converged { get; private set; }

    /// <summary>整张图没有任何可拟合的误差（空白图/全透明），一个图元都不必生成。</summary>
    public bool NothingToFit { get; private set; }

    private static readonly bool FitDebug =
        Environment.GetEnvironmentVariable("GEIMG_FIT_DEBUG") == "1";
    private long _dbgFrames, _dbgSteps, _dbgNull, _dbgEvals, _dbgPx;
    private long _dbgEvalTicks, _dbgEvalEmpty, _dbgEvalNoGain, _dbgHasBestFalse;
    private byte[]? _originalAlpha;
    private float[]? _edgeDistMap;
    private Color _alternateBg = Color.Black;
    private byte[]? _originalTargetData; // 原始目标数据备份（用于黑白交替时恢复）

    // 源图原始尺寸（缩放前），供 UI 显示分辨率百分比对应像素
    public int SourceOriginalWidth { get; private set; }
    public int SourceOriginalHeight { get; private set; }

    // 预览限频
    // 预览图像推送最小间隔（大图时按长边动态放大，避免频繁全图拷贝导致 GC 与 UI 卡顿）
    private int _previewIntervalMs = 150;
    private long _lastPreviewTicks;
    private static readonly long _stopwatchFreq = Stopwatch.Frequency;

    // 启用形状缓存（避免每次候选都 new List）
    private int _enabledShapeCount;
    private readonly int[] _enabledShapeMap = new int[3];

    private const double GIA_CENTER_X = 800.0;
    private const double GIA_CENTER_Y = 450.0;
    private const double GIA_FULL_W = 1600.0;
    private const double GIA_FULL_H = 900.0;
    private const double SAFETY_RATIO = 0.7;
    private const double GIA_SAFE_W = GIA_FULL_W * SAFETY_RATIO;
    private const double GIA_SAFE_H = GIA_FULL_H * SAFETY_RATIO;

    private bool _inPrecisionMode;
    private Rectangle _precisionRoi;

    // ── 分区拟合计划（Settings.Regions 非空时启用）──
    // 为空 = 走旧的两阶段路径，行为与改动前完全一致。
    private List<FitPhase>? _phases;
    private int _phaseIdx;

    /// <summary>一个调度阶段。<c>Limit</c> 是**累计**图元数的上限。</summary>
    private sealed record FitPhase(string Name, int Limit, RegionSpec[] Regions, double SizeScale);

    /// <summary>是否正在跑分区计划。</summary>
    public bool HasRegionPlan => _phases != null;

    /// <summary>当前阶段名（progress/日志用）。</summary>
    public string CurrentPhaseName =>
        _phases != null && _phaseIdx < _phases.Count ? _phases[_phaseIdx].Name
        : (_inPrecisionMode ? "precision" : "initial");
    private int _edgePadding;

    public bool IsRunning => _running;
    public bool IsPaused => _isPaused;
    private bool _isPaused;
    public int ShapeCount => _shapeCount;
    public int ImageWidth => _imgW;
    public int ImageHeight => _imgH;
    public int EdgePadding => _edgePadding;
    public int OriginalWidth => _imgW - _edgePadding * 2;
    public int OriginalHeight => _imgH - _edgePadding * 2;
    public Bitmap? CurrentImage => _currentImage;
    public Bitmap? TargetImage => _targetImage;
    public IReadOnlyList<ShapeData> AppliedShapes => _appliedShapes.AsReadOnly();
    public bool CanUndo => !_running && _historyCursor > 0;
    public bool CanRedo => !_running && _historyCursor >= 0 && _historyCursor < _history.Count - 1;
    public double TotalError => _totalError;
    public double InitialError => _initialError;
    public bool HasImage => _targetData != null;
    public bool InPrecisionMode => _inPrecisionMode;
    public Rectangle PrecisionRoi => _precisionRoi;
    public bool InitialFitCompleted { get; private set; }

    public Bitmap? GetPreviewImage()
    {
        if (_currentImage == null || _currentData == null) return _currentImage;

        var bmp = (Bitmap)_currentImage.Clone();
        // The detail renderer already carries the actual accumulated opacity. Masking
        // with source alpha would hide leaks and destroy semi-transparent gradients.
        if (Settings.UseDetail) return bmp;
        var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
        var bytes = new byte[data.Stride * data.Height];
        Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);

        var bg = GetBgColor();
        bool isOpaqueBg = !IsTransparentBg;

        if (isOpaqueBg)
        {
            byte bgB = bg.B, bgG = bg.G, bgR = bg.R;
            int pad = _edgePadding;
            int contentX0 = pad, contentY0 = pad;
            int contentX1 = _imgW - pad, contentY1 = _imgH - pad;
            int expandMargin = (int)Math.Ceiling(Math.Max(_imgW, _imgH) * 0.08);

            for (int y = 0; y < _imgH; y++)
            {
                for (int x = 0; x < _imgW; x++)
                {
                    bool inContent = x >= contentX0 && x < contentX1 && y >= contentY0 && y < contentY1;
                    if (!inContent)
                    {
                        int off = (y * _imgW + x) * 4;
                        byte b = bytes[off], g = bytes[off + 1], r = bytes[off + 2];
                        if (r == bgR && g == bgG && b == bgB)
                        {
                            bytes[off + 3] = 0;
                        }
                        else
                        {
                            int distX = 0, distY = 0;
                            if (x < contentX0) distX = contentX0 - x;
                            else if (x >= contentX1) distX = x - contentX1 + 1;
                            if (y < contentY0) distY = contentY0 - y;
                            else if (y >= contentY1) distY = y - contentY1 + 1;
                            int dist = Math.Max(distX, distY);
                            if (dist > expandMargin)
                                bytes[off + 3] = 0;
                            else
                                bytes[off + 3] = (byte)(255 * (1.0 - (double)dist / expandMargin));
                        }
                    }
                }
            }
        }
        else
        {
            if (_originalAlpha != null)
            {
                int threshold = Settings.AlphaThreshold;
                for (int i = 0; i < _imgW * _imgH; i++)
                {
                    if (_originalAlpha[i] < threshold)
                    {
                        bytes[i * 4 + 3] = 0;
                    }
                }
            }
        }

        Marshal.Copy(bytes, 0, data.Scan0, bytes.Length);
        bmp.UnlockBits(data);
        return bmp;
    }

    public bool IsTransparentBg => !Settings.UseAlternateBg && Settings.BgColorIndex == 2;

    public Bitmap? RenderShapesOnly()
    {
        if (_currentImage == null) return null;
        return RenderExportPreview(_currentImage.Size, _appliedShapes);
    }

    /// <summary>Draw a snapshot with the antialiased ellipse renderer used by GE-IMG exports.</summary>
    public static Bitmap RenderExportPreview(Size size, IReadOnlyList<ShapeData> shapes)
    {
        var pixels = ExportRaster.Render(size, shapes);
        var bmp = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb);
        BytesToBitmap(pixels, bmp);
        return bmp;
    }

    public FittingSettings Settings { get; set; } = new();

    public event Action<Bitmap?, int, double, double, int>? OnProgress;
    public event Action? OnCompleted;
    public event Action? OnShapeAdded;
    /// <summary>优化完成（只删不补）</summary>
    public event Action? OnOptimizeCompleted;

    /// <summary>
    /// 拟合循环<b>真正退出</b>时触发。
    /// <para>
    /// 与 <see cref="OnCompleted"/> 的区别很关键：<c>OnCompleted</c> 是在循环体内部同步触发的，
    /// 之后该循环还要走完推送进度、<c>await Task.Delay</c> 才会退出。若在 <c>OnCompleted</c> 里
    /// 立刻再启动一个循环（例如命令台顺序驱动"初步拟合 → 高精度拟合"两个阶段），
    /// 就会出现<b>两个循环短暂并行</b>、各自判定 <c>_shapeCount &gt;= maxShapes</c>，
    /// 结果是图元数比目标多 1。
    /// </para>
    /// <para>顺序驱动多阶段时应等这个事件，再启动下一阶段。</para>
    /// </summary>
    public event Action? OnLoopExited;

    /// <summary>分区计划的阶段切换（阶段名）。没有计划时不触发。</summary>
    public event Action<string>? OnPhaseChanged;

    /// <summary>拟合尺寸推算结果。</summary>
    public readonly record struct FitSize(int ScaledWidth, int ScaledHeight, int EdgePadding, int Width, int Height);

    /// <summary>
    /// 高分辨率确认闸门的阈值：**拟合分辨率**的长边超过它才需要确认。
    /// </summary>
    /// <remarks>
    /// 界面（<c>HighResWarningDialog</c>）与命令台（<c>--ack-high-res</c>）共用这一个值。
    /// 以前命令台比的是**源图**长边，于是「把 max-dim 压到 500」之后界面不再拦、命令行照样拦，
    /// 而提示还让人去做刚做过的事 —— agent 会在这里反复重试（实测）。
    /// </remarks>
    public const int HighResLongEdgeThreshold = 500;

    /// <summary>
    /// 算出闸门用的那个数：拟合分辨率的长边（缩放后、**不含**边缘补齐）。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="OriginalWidth"/> / <see cref="OriginalHeight"/> 同源：装载后
    /// <c>OriginalWidth = _imgW - _edgePadding*2 = fit.ScaledWidth</c>，
    /// 所以界面读引擎、命令台读会话设置，两边算出来是同一个数。
    /// </remarks>
    public static int GateLongEdge(int srcWidth, int srcHeight, FittingSettings settings)
    {
        var fit = ComputeFitSize(srcWidth, srcHeight, settings);
        return Math.Max(fit.ScaledWidth, fit.ScaledHeight);
    }

    /// <summary>
    /// 按给定设置推算一张图会被缩放到多大。
    /// <para>
    /// 计算最长边限制：
    ///   UseCustomMaxDim=true  → 原始最长边 × 百分比（100=原始尺寸）
    ///   UseCustomMaxDim=false → MaxDim&gt;0 用 MaxDim；MaxDim=0 用原始尺寸（硬上限保护）
    /// </para>
    /// 供 <see cref="LoadImage"/> 与命令台的 image info 共用——两处必须同源，否则
    /// agent 看到的"拟合分辨率"会和实际不符。
    /// </summary>
    public static FitSize ComputeFitSize(int srcWidth, int srcHeight, FittingSettings settings)
    {
        int maxDim;
        if (settings.UseCustomMaxDim)
        {
            int pct = Math.Clamp(settings.MaxDimPercent, 10, 100);
            maxDim = Math.Max(1, (int)Math.Round(Math.Max(srcWidth, srcHeight) * pct / 100.0));
            maxDim = Math.Min(maxDim, MAX_DIM_HARD);
        }
        else
        {
            maxDim = settings.MaxDim > 0 ? Math.Min(settings.MaxDim, MAX_DIM_HARD) : MAX_DIM_HARD;
        }

        double scale = 1.0;
        if (srcWidth > maxDim || srcHeight > maxDim)
            scale = maxDim / (double)Math.Max(srcWidth, srcHeight);

        int scaledW = Math.Max(1, (int)Math.Round(srcWidth * scale));
        int scaledH = Math.Max(1, (int)Math.Round(srcHeight * scale));
        int edgePadding = settings.EdgeAwareMode ? (int)Math.Ceiling(Math.Max(scaledW, scaledH) * 0.03) : 0;

        return new FitSize(scaledW, scaledH, edgePadding, scaledW + edgePadding * 2, scaledH + edgePadding * 2);
    }

    /// <summary>当前载入的源图路径（数据集导出要报出源图文件名）。</summary>
    public string? SourcePath { get; private set; }

    public void LoadImage(string path)
    {
        using var src = new Bitmap(path);
        LoadImage(src);
        SourcePath = path;
    }

    /// <summary>直接喂一张已解码的位图（插件契约走这条，免去临时文件往返）。</summary>
    public void LoadImage(Bitmap src)
    {
        _cts?.Cancel();
        _running = _isPaused = _inPrecisionMode = InitialFitCompleted = Converged = NothingToFit = false;
        _phases = null;
        _precisionRoi = Rectangle.Empty;
        SourcePath = null;
        _detail = null;
        Settings.ResolveKernel();
        SourceOriginalWidth = src.Width;
        SourceOriginalHeight = src.Height;

        // 随机源按设置重建：给了 Seed 就必须可复现，否则黄金测试无从谈起
        _rng = Settings.Seed.HasValue ? new Random(Settings.Seed.Value) : new Random();

        // 尺寸推算与 image info 共用同一份逻辑，避免两处漂移
        var fit = ComputeFitSize(src.Width, src.Height, Settings);
        _edgePadding = fit.EdgePadding;
        _imgW = fit.Width;
        _imgH = fit.Height;

        // 误差网格单元自适应：约 40×40 网格，避免大图下网格数量爆炸
        _errorGridSize = Math.Max(16, (int)Math.Ceiling(Math.Max(_imgW, _imgH) / 40.0));

        // 预览间隔随图片尺寸增大：500→150ms，1000→250ms，2000→500ms，更大→800ms
        int longEdge = Math.Max(_imgW, _imgH);
        _previewIntervalMs = longEdge <= 500 ? 150
            : longEdge <= 1000 ? 250
            : longEdge <= 2000 ? 500 : 800;

        var oldTarget = _targetImage;
        var oldImage = _currentImage;
        _targetImage = new Bitmap(_imgW, _imgH, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(_targetImage))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.Clear(Color.Transparent);
            if (Settings.UseDetail && (src.Width != fit.ScaledWidth || src.Height != fit.ScaledHeight))
            {
                // Avoid blending the outside of an opaque bitmap with transparent black.
                using var edges = new ImageAttributes();
                edges.SetWrapMode(WrapMode.TileFlipXY);
                g.DrawImage(src, new Rectangle(_edgePadding, _edgePadding, fit.ScaledWidth, fit.ScaledHeight),
                    0, 0, src.Width, src.Height, GraphicsUnit.Pixel, edges);
            }
            else g.DrawImage(src, _edgePadding, _edgePadding, fit.ScaledWidth, fit.ScaledHeight);
        }

        oldTarget?.Dispose();
        oldImage?.Dispose();
        _currentImage = new Bitmap(_imgW, _imgH, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(_currentImage))
        {
            // 黑白交替模式：强制用黑底初始化
            if (Settings.UseAlternateBg)
            {
                _alternateBg = Color.Black;
                g.Clear(Color.Black);
            }
            else
            {
                var bg = GetBgColor();
                g.Clear(bg == Color.Transparent ? Color.Black : bg);
            }
        }

        _targetData = BitmapToBytes(_targetImage);
        _currentData = BitmapToBytes(_currentImage);

        // 备份原始目标数据（用于黑白交替时恢复）
        _originalTargetData = new byte[_targetData.Length];
        Array.Copy(_targetData, _originalTargetData, _targetData.Length);

        _originalAlpha = new byte[_imgW * _imgH];
        for (int i = 0; i < _originalAlpha.Length; i++)
            _originalAlpha[i] = _targetData[i * 4 + 3];

        ResetCanvas();
        _shapeCount = 0;
        _appliedShapes.Clear();
        ResetHistory();
        _errorGridDirty = true;
        _errorGrid = null;
        UpdateEnabledShapeCache();
        _edgeDistMap = null;
        if (!Settings.UseDetail) BuildEdgeDistanceMap();
    }

    private void ResetCanvas()
    {
        if (_originalTargetData == null || _targetData == null || _currentData == null || _currentImage == null) return;
        _alternateBg = Color.Black;
        Array.Copy(_originalTargetData, _targetData, _targetData.Length);
        var bg = GetBgColor();
        if (Settings.UseDetail)
        {
            var raster = new LayerRaster(_imgW, _imgH, _edgePadding, Settings);
            if (raster.Dual) Array.Clear(_currentData);
            else FillCanvas(bg);
            _initialError = 0;
            for (int i = 0; i < _imgW * _imgH; i++)
                _initialError += raster.PixelError(raster.Target(_originalTargetData, i, out _), raster.Background);
        }
        else
        {
            FillCanvas(bg == Color.Transparent ? Color.Black : bg);
            ProcessTransparentPixels();
            _initialError = ComputeTotalSSD(_targetData, _currentData, _imgW, _imgH, _originalAlpha, Settings.PreserveTransparency ? Settings.AlphaThreshold : 0);
        }
        _totalError = _initialError;
        BytesToBitmap(_currentData, _currentImage);
    }

    /// <summary>
    /// 处理透明像素：透明像素的目标值替换为当前画布值，使其误差为0（仅在 PreserveTransparency 启用时生效）
    /// </summary>
    private void ProcessTransparentPixels()
    {
        if (_targetData == null || _currentData == null) return;
        if (!Settings.PreserveTransparency) return;

        int alphaThreshold = Settings.AlphaThreshold;
        for (int i = 0; i < _targetData.Length; i += 4)
        {
            byte ta = _targetData[i + 3];
            if (ta < alphaThreshold)
            {
                _targetData[i] = _currentData[i];
                _targetData[i + 1] = _currentData[i + 1];
                _targetData[i + 2] = _currentData[i + 2];
                _targetData[i + 3] = 255;
            }
            else
            {
                float blend = ta / 255f;
                _targetData[i] = (byte)(_targetData[i] * blend + _currentData[i] * (1 - blend));
                _targetData[i + 1] = (byte)(_targetData[i + 1] * blend + _currentData[i + 1] * (1 - blend));
                _targetData[i + 2] = (byte)(_targetData[i + 2] * blend + _currentData[i + 2] * (1 - blend));
                _targetData[i + 3] = 255;
            }
        }
    }

    /// <summary>
    /// 用指定颜色填充当前画布数据
    /// </summary>
    private void FillCanvas(Color c)
    {
        if (_currentData == null) return;
        for (int i = 0; i < _currentData.Length; i += 4)
        {
            _currentData[i] = c.B;
            _currentData[i + 1] = c.G;
            _currentData[i + 2] = c.R;
            _currentData[i + 3] = 255;
        }
    }

    /// <summary>
    /// 黑白交替底色切换：在拟合过程中周期性切换黑底/白底，
    /// 让深色区和浅色区都能被拟合覆盖，避免单一底色导致同色区域无法拟合。
    /// </summary>
    private void SwitchBackground()
    {
        if (_targetData == null || _currentData == null || _originalTargetData == null) return;

        _alternateBg = (_alternateBg == Color.Black) ? Color.White : Color.Black;

        // 1. 恢复原始目标数据（防止前一段拟合累积的偏差污染下一段）
        Array.Copy(_originalTargetData, _targetData, _targetData.Length);

        // 2. 清空画布为新底色
        FillCanvas(_alternateBg);

        // 3. 重新处理透明像素（用新底色替代透明区域）
        ProcessTransparentPixels();

        // 4. 重绘所有已有形状
        foreach (var shape in _appliedShapes)
            ApplyShape(shape);

        // 5. 同步到 _currentImage 并重算误差
        if (_currentImage != null)
            BytesToBitmap(_currentData, _currentImage);

        _totalError = ComputeTotalSSD(_targetData, _currentData, _imgW, _imgH, _originalAlpha, Settings.PreserveTransparency ? Settings.AlphaThreshold : 0);
        _errorGridDirty = true;
        _errorGrid = null;
    }

    public Color GetBgColor()
    {
        // 黑白交替模式：返回当前交替底色（黑或白），覆盖 BgColorIndex
        if (Settings.UseAlternateBg) return _alternateBg;
        return Settings.BgColorIndex switch
        {
            1 => Color.White,
            2 => Color.Transparent,
            _ => Color.Black
        };
    }

    public void Start()
    {
        if (_targetData == null || _running) return;
        PrepareSearch();
        Converged = false;
        NothingToFit = false;
        _consecutiveFailedTries = 0;
        // 有分区就走引擎内置的阶段计划；没有则完全沿用旧路径（外部驱动的两阶段）。
        _phases = (Settings.Regions != null && Settings.Regions.Count > 0) ? BuildPlan() : null;
        _phaseIdx = 0;
        _inPrecisionMode = false;
        // 首个阶段也广播一次，否则调用方看不到它（只有切换时才发）
        if (_phases != null && _phases.Count > 0) OnPhaseChanged?.Invoke(_phases[0].Name);
        _running = true;
        _isPaused = false;
        InitialFitCompleted = false;
        _errorGridDirty = true;
        _cts = new CancellationTokenSource();
        RunLoop();
    }

    public void Pause()
    {
        if (_running)
        {
            _isPaused = true;
            _running = false;
            _cts?.Cancel();
        }
    }

    public void Resume()
    {
        if (_targetData == null || !_isPaused) return;
        _isPaused = false;
        _running = true;
        _errorGridDirty = true;
        _cts = new CancellationTokenSource();
        RunLoop();
    }

    public void Clear()
    {
        _detail = null;
        _running = false;
        _isPaused = false;
        InitialFitCompleted = false;
        _cts?.Cancel();
        Settings.ResolveKernel();
        ResetCanvas();
        _shapeCount = 0;
        NothingToFit = Converged = false;
        _appliedShapes.Clear();
        ResetHistory();
        _errorGridDirty = true;
        _errorGrid = null;
        _phases = null;
        _phaseIdx = 0;
        _inPrecisionMode = false;
        _precisionRoi = Rectangle.Empty;
    }

    public void Reset()
    {
        Clear();
        Settings.ScaleFactor = 0;
        _targetImage?.Dispose();
        _targetImage = null;
        _currentImage?.Dispose();
        _currentImage = null;
        _targetData = null;
        _currentData = null;
        _originalTargetData = _originalAlpha = null;
        _edgeDistMap = null;
        SourcePath = null;
        _initialError = _totalError = 0;
    }

    /// <summary>
    /// 超过这个数就属于"可能压垮 UGC 沙箱"的量级：不再拦，但调用方必须提示用户。
    /// 5000 是历史硬上限，实测 5000 个客户端控件在沙箱里已经比较吃紧了。
    /// </summary>
    public const int ShapeCountCaution = 5000;

    public void StartPrecisionFit(int addCount)
    {
        if (_targetData == null || _currentData == null || _running) return;
        // 不再夹到 5000：分区精修时"全局 4000 + 两张脸各 1000"这种分配是被允许的。
        // 风险由上层负责提示（CLI 警告 / GUI 确认框 / 导出时的 Lua 分区加载）。
        Settings.MaxShapes += addCount;
        PrepareSearch();
        Converged = false;
        NothingToFit = false;
        _consecutiveFailedTries = 0;
        _phases = null;          // 显式精度阶段 = 旧路径，清掉任何残留的分区计划
        _phaseIdx = 0;
        _inPrecisionMode = true;
        InitialFitCompleted = false;
        _errorGridDirty = true;
        _running = true;
        _isPaused = false;
        _cts = new CancellationTokenSource();
        RunLoop();
    }

    /// <summary>Fitted-canvas pixels, including the same padding as the shape coordinates.</summary>
    public void SetPrecisionRoi(Rectangle roi)
    {
        _precisionRoi = Rectangle.Intersect(new Rectangle(0, 0, _imgW, _imgH), roi);
    }

    public void RebuildFromShapes(List<ShapeData> surviving)
    {
        RebuildFromShapes(surviving, _alternateBg);
    }

    /// <summary>Import a finished plugin result as one undoable editing operation.</summary>
    public void ImportFit(List<ShapeData> shapes, bool initialFitCompleted, bool converged)
    {
        if (_targetData == null) throw new InvalidOperationException("Load a target image first.");
        RebuildFromShapes(shapes);
        InitialFitCompleted = initialFitCompleted;
        Converged = converged;
        NothingToFit = shapes.Count == 0 && _initialError == 0;
        CaptureHistory();
    }

    private void RebuildFromShapes(List<ShapeData> surviving, Color alternateBg)
    {
        _detail = null;
        Settings.ResolveKernel();
        _running = false;
        _isPaused = false;
        _cts?.Cancel();

        // 黑白交替模式下，目标透明像素的替代色也依赖当前底色；重建前恢复原始目标数据。
        _alternateBg = alternateBg;
        if (_targetData != null && _originalTargetData != null)
        {
            Array.Copy(_originalTargetData, _targetData, _targetData.Length);
        }

        var bg = GetBgColor();
        var fillBg = bg == Color.Transparent ? Color.Black : bg;
        _currentData = new byte[_imgW * _imgH * 4];
        FillCanvas(fillBg);
        ProcessTransparentPixels();

        _appliedShapes.Clear();
        _appliedShapes.AddRange(surviving.Select(CloneShape));
        if (Settings.UseDetail)
        {
            var raster = new LayerRaster(_imgW, _imgH, _edgePadding, Settings);
            (_initialError, _totalError) = raster.Render(_appliedShapes, _originalTargetData, _currentData);
        }
        else
        {
            foreach (var shape in _appliedShapes) ApplyShape(shape);
            _totalError = _targetData == null ? 0 : ComputeTotalSSD(_targetData, _currentData, _imgW, _imgH, _originalAlpha, Settings.PreserveTransparency ? Settings.AlphaThreshold : 0);
        }

        if (_currentImage != null && _currentData != null)
            BytesToBitmap(_currentData, _currentImage);

        _shapeCount = _appliedShapes.Count;
        _errorGridDirty = true;
        _errorGrid = null;
        _phases = null;
        _phaseIdx = 0;
        _inPrecisionMode = false;
        _precisionRoi = Rectangle.Empty;
    }

    /// <summary>回到上一次完成操作后的形状快照。仅在引擎停止时允许。</summary>
    public bool Undo()
    {
        if (!CanUndo) return false;
        _historyCursor--;
        RestoreHistory(_history[_historyCursor]);
        return true;
    }

    /// <summary>恢复下一次已完成操作后的形状快照。仅在引擎停止时允许。</summary>
    public bool Redo()
    {
        if (!CanRedo) return false;
        _historyCursor++;
        RestoreHistory(_history[_historyCursor]);
        return true;
    }

    private void ResetHistory()
    {
        _history.Clear();
        _historyCursor = -1;
        CaptureHistory();
    }

    private void CaptureHistory()
    {
        if (_historyCursor < _history.Count - 1)
            _history.RemoveRange(_historyCursor + 1, _history.Count - _historyCursor - 1);
        _history.Add(new HistoryState(_appliedShapes.Select(CloneShape).ToList(), _alternateBg));
        _historyCursor = _history.Count - 1;
    }

    private void RestoreHistory(HistoryState state)
    {
        RebuildFromShapes(state.Shapes, state.AlternateBg);
    }

    private static ShapeData CloneShape(ShapeData s) => new()
    {
        Type = s.Type, X = s.X, Y = s.Y, Radius = s.Radius, Rx = s.Rx, Ry = s.Ry,
        Angle = s.Angle, R = s.R, G = s.G, B = s.B, A = s.A
    };

    private sealed record HistoryState(List<ShapeData> Shapes, Color AlternateBg);

    /// <summary>Compatibility entry point for event-driven hosts.</summary>
    public async void OptimizeExisting(double ratio = .2, bool roiOnly = false)
    {
        try { await OptimizeExistingAsync(ratio, roiOnly); }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// Reduce primitive count based on each layer's visible contribution. The region
    /// restricts centers only. Keep the selected region so the next fit can refill it.
    /// Cancellation leaves the original stack unchanged.
    /// </summary>
    public async Task<int> OptimizeExistingAsync(double ratio = .2, bool roiOnly = false,
        CancellationToken cancellationToken = default)
    {
        if (!double.IsFinite(ratio) || ratio < 0 || ratio > 1)
            throw new ArgumentOutOfRangeException(nameof(ratio));
        cancellationToken.ThrowIfCancellationRequested();
        if (_running || _originalTargetData == null || _appliedShapes.Count == 0 || ratio == 0 ||
            (roiOnly && (_precisionRoi.Width <= 0 || _precisionRoi.Height <= 0)))
        {
            if (!_running) OnOptimizeCompleted?.Invoke();
            return 0;
        }

        _cts?.Cancel();
        _detail = null;
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _cts = operation;
        var token = operation.Token;
        var source = _originalTargetData;
        var before = _appliedShapes.Select(CloneShape).ToList();
        var selection = _precisionRoi;
        int w = _imgW, h = _imgH, pad = _edgePadding;
        var config = Settings.Copy();
        config.ResolveKernel();
        _running = true;
        _isPaused = false;
        try
        {
            var keep = await Task.Run(() => new LayerPruning(w, h, pad, source, config, token)
                .Reduce(before, ratio, roiOnly ? selection : null), token);
            token.ThrowIfCancellationRequested();
            if (_cts != operation || source != _originalTargetData) return 0;
            _cts = null;
            _running = false;
            int removed = before.Count - keep.Count;
            if (removed > 0)
            {
                RebuildFromShapes(keep);
                _precisionRoi = selection;
                InitialFitCompleted = NothingToFit = Converged = false;
                CaptureHistory();
            }
            OnOptimizeCompleted?.Invoke();
            return removed;
        }
        finally
        {
            if (_cts == operation)
            {
                _cts = null;
                _running = _isPaused = false;
            }
        }
    }

    public Bitmap? RenderShapes(List<ShapeData> shapes)
    {
        if (_targetData == null) return null;
        Settings.ResolveKernel();
        var bmp = new Bitmap(_imgW, _imgH, PixelFormat.Format32bppArgb);
        var data = new byte[_imgW * _imgH * 4];
        if (Settings.UseDetail)
        {
            new LayerRaster(_imgW, _imgH, _edgePadding, Settings).Render(shapes, null, data);
            BytesToBitmap(data, bmp);
            return bmp;
        }

        var bg = GetBgColor();
        var fillBg = bg == Color.Transparent ? Color.Black : bg;
        for (int i = 0; i < data.Length; i += 4)
        {
            data[i] = fillBg.B;
            data[i + 1] = fillBg.G;
            data[i + 2] = fillBg.R;
            data[i + 3] = fillBg.A;
        }

        foreach (var shape in shapes)
        {
            var (x0, y0, x1, y1) = GetBounds(shape, false);
            double a = shape.A;
            int sr = shape.R, sg = shape.G, sb = shape.B;

            int cx0 = Math.Max(0, x0), cy0 = Math.Max(0, y0);
            int cx1 = Math.Min(_imgW, x1), cy1 = Math.Min(_imgH, y1);

            for (int y = cy0; y < cy1; y++)
            {
                for (int x = cx0; x < cx1; x++)
                {
                    double w4 = WeightAt(x + 0.5, y + 0.5, shape);
                    if (w4 > 0)
                    {
                        double aw = a * w4;
                        int off = (y * _imgW + x) * 4;
                        data[off] = (byte)Math.Round(data[off] + aw * (sb - data[off]));
                        data[off + 1] = (byte)Math.Round(data[off + 1] + aw * (sg - data[off + 1]));
                        data[off + 2] = (byte)Math.Round(data[off + 2] + aw * (sr - data[off + 2]));
                    }
                }
            }
        }

        BytesToBitmap(data, bmp);
        return bmp;
    }

    /// <summary>
    /// 把图元的中心与尺寸从**拟合分辨率**换算到**源图像素**（数据集导出用）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>_appliedShapes</c> 的坐标是拟合分辨率下的（还带边缘感知补出来的
    /// <see cref="EdgePadding"/>），而"源图像素"指的是**原图自己的尺寸**
    /// （<see cref="SourceOriginalWidth"/> / <see cref="SourceOriginalHeight"/>）。
    /// </para>
    /// <para>
    /// 注意别拿 <see cref="OriginalWidth"/> 来算：那个属性返回的是"拟合分辨率下的内容宽"
    /// （<c>_imgW - 2*pad</c>），在原图被缩放时它比真实源图小。我第一版就是踩了这个名字的坑——
    /// 用它算出来的比例恰好是 1，换算成了空操作（851 宽的坐标被当成 919 宽的源图坐标）。
    /// </para>
    /// <para>
    /// GIA 导出（<see cref="ExportToJson"/>）**不用**这个换算：它把拟合空间直接当画布基准，
    /// 与预览的摆法自洽（内容与映射同在拟合尺度上），所以那里保持原样。
    /// </para>
    /// </remarks>
    public (double x, double y, double w, double h) ShapeToSource(ShapeData shape)
    {
        double contentW = Math.Max(1, _imgW - _edgePadding * 2);
        double contentH = Math.Max(1, _imgH - _edgePadding * 2);
        int srcW = SourceOriginalWidth > 0 ? SourceOriginalWidth : (int)contentW;
        int srcH = SourceOriginalHeight > 0 ? SourceOriginalHeight : (int)contentH;
        double kx = srcW / contentW;
        double ky = srcH / contentH;

        double x = (shape.X - _edgePadding) * kx;
        double y = (shape.Y - _edgePadding) * ky;
        double w = (shape.Type == "circle" ? shape.Radius * 2 : shape.Rx * 2) * kx;
        double h = (shape.Type == "circle" ? shape.Radius * 2 : shape.Ry * 2) * ky;
        return (x, y, w, h);
    }

    /// <summary>取一份误差网格快照（分块误差，按行优先）。agent 用它定位"哪块最差"。</summary>
    public double[]? GetErrorGridSnapshot(out int cols, out int rows)
    {
        if (_targetData == null || _currentData == null) { cols = rows = 0; return null; }
        if (_errorGridDirty || _errorGrid == null) BuildErrorGrid();
        cols = _errorGridW;
        rows = _errorGridH;
        if (_errorGrid == null || cols <= 0 || rows <= 0) return null;
        return (double[])_errorGrid.Clone();
    }

    public (double scale, double offX, double offY) ComputeMapping()
    {
        int origW = OriginalWidth > 0 ? OriginalWidth : _imgW;
        int origH = OriginalHeight > 0 ? OriginalHeight : _imgH;
        double autoScale = Math.Min(GIA_SAFE_W / origW, GIA_SAFE_H / origH);
        double scale = Settings.ScaleFactor > 0 ? Settings.ScaleFactor : autoScale;
        double offX = GIA_CENTER_X - (origW * scale) / 2.0;
        double offY = GIA_CENTER_Y - (origH * scale) / 2.0;
        return (scale, offX, offY);
    }

    public double GetAutoScale()
    {
        int origW = OriginalWidth > 0 ? OriginalWidth : _imgW;
        int origH = OriginalHeight > 0 ? OriginalHeight : _imgH;
        if (origW == 0 || origH == 0) return 0;
        return Math.Min(GIA_SAFE_W / origW, GIA_SAFE_H / origH);
    }

    public string ExportToJson(GiaProjectType projectType, string objectName, uint idStart, int groupPackSize = 500, string? userUid = null)
    {
        var (scale, offX, offY) = ComputeMapping();

        var root = new Dictionary<string, object>
        {
            ["filename"] = objectName,
            ["project_type"] = projectType == GiaProjectType.AssetGroup ? "asset_group" : "ui_control",
            ["id_start"] = (long)idStart,
            ["group_pack_size"] = groupPackSize,
            ["object_name"] = objectName,
        };

        if (projectType == GiaProjectType.AssetGroup)
        {
            var children = new List<Dictionary<string, object>>();
            int shapeIdx = 0;

            foreach (var shape in _appliedShapes)
            {
                // 这里**不做**源图换算：ComputeMapping 是用 OriginalWidth/Height（拟合分辨率下的
                // 内容尺寸）算出来的，两者同处拟合尺度，与预览的摆法自洽。见 ShapeToSource 的备注。
                double adjX = shape.X - _edgePadding;
                double adjY = shape.Y - _edgePadding;
                double giaX = offX + adjX * scale;
                double giaY = offY + (OriginalHeight - adjY) * scale;

                float w, h, rot;
                if (shape.Type == "circle")
                {
                    w = h = (float)(shape.Radius * 2 * scale);
                    rot = 0;
                }
                else
                {
                    w = (float)(shape.Rx * 2 * scale);
                    h = (float)(shape.Ry * 2 * scale);
                    rot = (float)(-shape.Angle * 180.0 / Math.PI);
                }

                string color = $"#{shape.R:X2}{shape.G:X2}{shape.B:X2}";
                int opacity = (int)(shape.A * 100);

                children.Add(new Dictionary<string, object>
                {
                    ["name"] = $"{objectName}_{shapeIdx + 1}",
                    ["x"] = Math.Round(giaX, 1),
                    ["y"] = Math.Round(giaY, 1),
                    ["width"] = Math.Round(w, 1),
                    ["height"] = Math.Round(h, 1),
                    ["rotation"] = Math.Round(rot, 1),
                    ["color"] = color,
                    ["opacity"] = opacity,
                });
                shapeIdx++;
            }

            var groups = new List<Dictionary<string, object>>
            {
                new()
                {
                    ["group_id"] = (long)idStart,
                    ["group_name"] = objectName,
                    ["children"] = children,
                }
            };
            root["objects"] = groups;
        }
        else
        {
            var objList = new List<Dictionary<string, object>>();
            int shapeIdx = 0;

            foreach (var shape in _appliedShapes)
            {
                // 这里**不做**源图换算：ComputeMapping 是用 OriginalWidth/Height（拟合分辨率下的
                // 内容尺寸）算出来的，两者同处拟合尺度，与预览的摆法自洽。见 ShapeToSource 的备注。
                double adjX = shape.X - _edgePadding;
                double adjY = shape.Y - _edgePadding;
                double giaX = offX + adjX * scale;
                double giaY = offY + (OriginalHeight - adjY) * scale;

                float w, h, rot;
                if (shape.Type == "circle")
                {
                    w = h = (float)(shape.Radius * 2 * scale);
                    rot = 0;
                }
                else
                {
                    w = (float)(shape.Rx * 2 * scale);
                    h = (float)(shape.Ry * 2 * scale);
                    rot = (float)(-shape.Angle * 180.0 / Math.PI);
                }

                string color = $"#{shape.R:X2}{shape.G:X2}{shape.B:X2}";
                int opacity = (int)(shape.A * 100);
                string objType = w == h ? "circle" : "ellipse";

                objList.Add(new Dictionary<string, object>
                {
                    ["type"] = objType,
                    ["name"] = $"{objectName}_{shapeIdx + 1}",
                    ["x"] = Math.Round(giaX, 1),
                    ["y"] = Math.Round(giaY, 1),
                    ["width"] = Math.Round(w, 1),
                    ["height"] = Math.Round(h, 1),
                    ["rotation"] = Math.Round(rot, 1),
                    ["color"] = color,
                    ["opacity"] = opacity,
                });
                shapeIdx++;
            }
            root["objects"] = objList;
        }

        var settings = new Dictionary<string, object>();
        if (!string.IsNullOrEmpty(userUid))
            settings["user_uid"] = userUid;
        if (settings.Count > 0)
            root["settings"] = settings;

        ValidateExportData(root, projectType);

        var options = new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        return System.Text.Json.JsonSerializer.Serialize(root, options);
    }

    private void ValidateExportData(Dictionary<string, object> root, GiaProjectType projectType)
    {
        if (!root.TryGetValue("objects", out var objectsObj))
            throw new InvalidOperationException("导出数据校验失败: objects 为空");
        if (!root.ContainsKey("filename"))
            throw new InvalidOperationException("导出数据校验失败: 缺少 filename");
        if (!root.ContainsKey("project_type"))
            throw new InvalidOperationException("导出数据校验失败: 缺少 project_type");

        if (projectType == GiaProjectType.AssetGroup)
        {
            if (objectsObj is not List<Dictionary<string, object>> groups)
                throw new InvalidOperationException("导出数据校验失败: objects 格式无效");

            foreach (var group in groups)
            {
                if (!group.ContainsKey("group_id"))
                    throw new InvalidOperationException("导出数据校验失败: group 缺少 group_id");
                if (!group.ContainsKey("group_name"))
                    throw new InvalidOperationException("导出数据校验失败: group 缺少 group_name");
                if (!group.TryGetValue("children", out var childrenObj) || childrenObj is not List<Dictionary<string, object>> children)
                    throw new InvalidOperationException("导出数据校验失败: group 缺少 children");
                if (children.Count == 0)
                    throw new InvalidOperationException("导出数据校验失败: group 的 children 为空");

                foreach (var child in children)
                    ValidateChildObject(child);
            }
        }
        else
        {
            if (objectsObj is not List<Dictionary<string, object>> objects)
                throw new InvalidOperationException("导出数据校验失败: objects 格式无效");
            if (objects.Count == 0)
                throw new InvalidOperationException("导出数据校验失败: objects 为空");

            foreach (var obj in objects)
            {
                if (!obj.ContainsKey("type"))
                    throw new InvalidOperationException("导出数据校验失败: ui_control 对象缺少 type");
                if (!obj.ContainsKey("name"))
                    throw new InvalidOperationException("导出数据校验失败: ui_control 对象缺少 name");
                ValidateChildObject(obj);
            }
        }
    }

    private void ValidateChildObject(Dictionary<string, object> child)
    {
        bool hasX = child.ContainsKey("x") || child.ContainsKey("display_x");
        bool hasY = child.ContainsKey("y") || child.ContainsKey("display_y");
        if (!hasX)
            throw new InvalidOperationException("导出数据校验失败: 对象缺少 x 或 display_x");
        if (!hasY)
            throw new InvalidOperationException("导出数据校验失败: 对象缺少 y 或 display_y");
        if (!child.ContainsKey("width"))
            throw new InvalidOperationException("导出数据校验失败: 对象缺少 width");
        if (!child.ContainsKey("height"))
            throw new InvalidOperationException("导出数据校验失败: 对象缺少 height");

        bool hasColor = child.ContainsKey("color") || child.ContainsKey("color_argb");
        if (!hasColor)
            throw new InvalidOperationException("导出数据校验失败: 对象缺少 color 或 color_argb");

        if (child.TryGetValue("id", out var idObj))
        {
            long childId = Convert.ToInt64(idObj);
            if (childId % 2 == 0)
                throw new InvalidOperationException($"导出数据校验失败: id ({childId}) 必须为奇数");
        }

        if (child.TryGetValue("x", out var xObj))
        {
            double xVal = Convert.ToDouble(xObj);
            if (xVal < 0 || xVal > 1600)
                throw new InvalidOperationException($"导出数据校验失败: x ({xVal}) 超出有效范围 [0, 1600]");
        }
        if (child.TryGetValue("y", out var yObj))
        {
            double yVal = Convert.ToDouble(yObj);
            if (yVal < 0 || yVal > 900)
                throw new InvalidOperationException($"导出数据校验失败: y ({yVal}) 超出有效范围 [0, 900]");
        }

        if (child.TryGetValue("color", out var colorObj))
        {
            string? colorStr = colorObj.ToString();
            if (string.IsNullOrEmpty(colorStr) || colorStr[0] != '#' || colorStr.Length != 7)
                throw new InvalidOperationException($"导出数据校验失败: color ({colorStr}) 格式无效，应为 #RRGGBB");
        }
        if (child.TryGetValue("opacity", out var opObj))
        {
            int opacity = Convert.ToInt32(opObj);
            if (opacity < 0 || opacity > 100)
                throw new InvalidOperationException($"导出数据校验失败: opacity ({opacity}) 超出有效范围 [0, 100]");
        }
    }

    public Rectangle ScreenRectToImageRect(Point p1, Point p2, float canvasZoom, PointF canvasPan, int clientW, int clientH, RectangleF imageDestRect)
    {
        if (_currentImage == null) return Rectangle.Empty;

        float sx1 = Math.Min(p1.X, p2.X), sy1 = Math.Min(p1.Y, p2.Y);
        float sx2 = Math.Max(p1.X, p2.X), sy2 = Math.Max(p1.Y, p2.Y);

        if (imageDestRect.Width <= 0 || imageDestRect.Height <= 0) return Rectangle.Empty;
        float imgLeft = imageDestRect.X;
        float imgTop = imageDestRect.Y;
        double scaleX = _imgW / (double)imageDestRect.Width;
        double scaleY = _imgH / (double)imageDestRect.Height;
        int ix1 = Math.Clamp((int)Math.Floor((sx1 - imgLeft) * scaleX), 0, _imgW);
        int iy1 = Math.Clamp((int)Math.Floor((sy1 - imgTop) * scaleY), 0, _imgH);
        int ix2 = Math.Clamp((int)Math.Ceiling((sx2 - imgLeft) * scaleX), 0, _imgW);
        int iy2 = Math.Clamp((int)Math.Ceiling((sy2 - imgTop) * scaleY), 0, _imgH);
        
        return Rectangle.FromLTRB(ix1, iy1, ix2, iy2);
    }

    /// <summary>
    /// 把 Settings.Regions 摊成阶段序列：全局 → 各独占区 → 倾斜区 → 修复。
    /// 预算是零和的，所以末段一定收在 MaxShapes；没给 RepairShare 就不留修复段。
    /// </summary>
    private List<FitPhase> BuildPlan()
    {
        var regions = Settings.Regions ?? new List<RegionSpec>();
        int total = Math.Max(1, Settings.MaxShapes);
        double repair = Math.Clamp(Settings.RepairShare, 0.0, 0.6);
        int repairN = (int)Math.Round(total * repair);
        int workBudget = Math.Max(1, total - repairN);

        // 独占份额夹到 0.85：必须给全局留一点铺底预算，否则底色都铺不满。
        double rawShare = regions.Sum(r => Math.Max(0.0, r.Share));
        double shareK = rawShare > 0.85 ? 0.85 / rawShare : 1.0;
        double shareSum = rawShare * shareK;

        var phases = new List<FitPhase>();
        int cursor;

        if (shareSum <= 0)
        {
            // 所有区都不独占预算 → 从第一阶段起就按权重倾斜（不额外开阶段，避免零长度）。
            phases.Add(new FitPhase("global+region",
                                    workBudget,
                                    regions.ToArray(),
                                    regions.Count > 0 ? regions.Average(r => Math.Max(0.12, r.SizeScale)) : 1.0));
            cursor = workBudget;
        }
        else
        {
            int coarseEnd = workBudget - (int)Math.Round(total * shareSum);
            coarseEnd = Math.Clamp(coarseEnd, Math.Min(workBudget, (int)(total * 0.10)), workBudget);
            phases.Add(new FitPhase("global", coarseEnd, Array.Empty<RegionSpec>(), 1.0));
            cursor = coarseEnd;

            foreach (var r in regions.Where(x => x.Share > 0))
            {
                cursor += (int)Math.Round(total * r.Share * shareK);
                phases.Add(new FitPhase($"region:{r.Name}",
                                        Math.Min(workBudget, cursor),
                                        new[] { r },
                                        Math.Max(0.12, r.SizeScale)));
            }
            cursor = Math.Min(workBudget, cursor);
        }

        if (repairN > 0)
            phases.Add(new FitPhase("repair", total, Array.Empty<RegionSpec>(), 1.0));

        // 末段必须收在 total，否则会提前收工
        if (phases[^1].Limit < total)
            phases.Add(new FitPhase("final", total, Array.Empty<RegionSpec>(), 1.0));

        return phases;
    }
    /// <summary>
    /// 当前阶段的累计图元上限。**必须实时算**：阶段切换发生在内层循环里，
    /// 若沿用帧首缓存的上限，切换后会立刻命中旧上限而直接收尾（实测踩过）。
    /// </summary>
    private int CurrentLimit()
    {
        if (_phases != null) return _phases[_phaseIdx].Limit;
        int max = Settings.MaxShapes;
        if (!_inPrecisionMode && max > 0)
            max = Math.Max(1, (int)(max * (1.0 - Math.Clamp(Settings.ReserveRatio, 0, 100) / 100.0)));
        return max;
    }
    private async void RunLoop()
    {
        var token = _cts?.Token ?? CancellationToken.None;

        try
        {
            if (_targetData == null || _currentData == null) return;
            while (_running && !token.IsCancellationRequested)
            {
                if (FitDebug) _dbgFrames++;
                if (SearchExhausted && _shapeCount < CurrentLimit())
                {
                    if (NextRegion()) continue;
                    await RefineAsync(RefinementPasses, token);
                    token.ThrowIfCancellationRequested();
                    RefreshPreview();
                    _detail = null;
                    Converged = true;
                    NothingToFit = _shapeCount == 0 && _totalError <= 0;
                    _running = false;
                    _isPaused = false;
                    if (_inPrecisionMode) { _inPrecisionMode = false; _precisionRoi = Rectangle.Empty; }
                    CaptureHistory();
                    OnCompleted?.Invoke();
                    return;
                }

                // 完全没有可拟合的误差（例如整张图都是透明的）：立刻收工。
                // 否则会一路磨到目标数或超时——自测时一张生成坏了的空白图就这样白跑了 30 秒，
                // 调用方还以为是"拟合太慢"。图元非空时不走这条路，避免与"提前收敛"混淆。
                if (_shapeCount == 0 && _totalError <= 0 && _detail == null)
                {
                    NothingToFit = true;
                    _running = false;
                    _isPaused = false;
                    CaptureHistory();
                    OnCompleted?.Invoke();
                    return;
                }

                int stepsPerFrame = Math.Max(1, Settings.Speed);
                long frameStart = Stopwatch.GetTimestamp();

                for (int i = 0; i < stepsPerFrame; i++)
                {
                    if (token.IsCancellationRequested) return;
                    if (_shapeCount >= CurrentLimit())
                    {
                        if (NextRegion()) continue;
                        await RefineAsync(RefinementPasses, token);
                        token.ThrowIfCancellationRequested();
                        // 计划跑完：清掉计划标记，且**不置 InitialFitCompleted**，
                        // 否则外部适配器会再接力一次精度阶段，等于跑两遍。
                        // hadPlan 必须在清空之前取，否则下面的条件永远为真。
                        bool hadPlan = _phases != null;
                        _phases = null;
                        _running = false;
                        _isPaused = false;
                        if (_inPrecisionMode)
                        {
                            _inPrecisionMode = false;
                            _precisionRoi = Rectangle.Empty;
                        }
                        else if (Settings.ReserveRatio > 0 && !hadPlan)
                        {
                            InitialFitCompleted = true;
                        }
                        RefreshPreview();
                        _detail = null;
                        CaptureHistory();
                        OnProgress?.Invoke(_currentImage, _shapeCount, Improvement, Rmse, (int)Math.Clamp(Improvement, 0, 100));
                        OnCompleted?.Invoke();
                        return;
                    }
                    if (AtCheckpoint)
                    {
                        await RefineAsync(1, token);
                        token.ThrowIfCancellationRequested();
                        _checkpoints.Dequeue();
                    }
                    AdvanceSearch(token);
                    if (SearchExhausted || Stopwatch.GetElapsedTime(frameStart).TotalMilliseconds >= 24) break;
                }

                // 预览限频：仅在距上次推送 ≥ 150ms 时才推送图像
                long nowTicks = Stopwatch.GetTimestamp();
                bool shouldPushImage = (nowTicks - _lastPreviewTicks) * 1000 >= _previewIntervalMs * _stopwatchFreq;
                if (shouldPushImage)
                {
                    _lastPreviewTicks = nowTicks;
                    RefreshPreview();
                }

                double pct = _initialError > 0 ? (1 - _totalError / _initialError) * 100 : 0;
                double rmse = _imgW * _imgH > 0 ? Math.Sqrt(_totalError / (_imgW * _imgH * 3.0)) : 0;
                // 数值每次推送；图像仅在限频窗口内推送
                OnProgress?.Invoke(shouldPushImage ? _currentImage : null, _shapeCount, pct, rmse, (int)Math.Clamp(pct, 0, 100));

                await Task.Delay(10, token);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            DumpFitDebug();
            // 循环彻底结束才通知——调用方靠它判断"可以安全启动下一个阶段了"
            OnLoopExited?.Invoke();
        }
    }

    #region Algorithm

    private void DbgEvalEnd(long t0)
    {
        if (FitDebug) _dbgEvalTicks += Stopwatch.GetTimestamp() - t0;
    }

    /// <summary>把本次拟合的诊断计数打到 stderr（仅 GEIMG_FIT_DEBUG=1）。</summary>
    private void DumpFitDebug()
    {
        if (!FitDebug) return;
        double evalMs = _dbgEvalTicks * 1000.0 / Stopwatch.Frequency;
        Console.Error.WriteLine(
            $"[fitdbg] phase={_phaseDebugName} 图元={_shapeCount}/{Settings.MaxShapes} "
            + $"帧={_dbgFrames} 步={_dbgSteps} 空转={_dbgNull} 评估次数={_dbgEvals} "
            + $"扫描像素={_dbgPx / 1_000_000.0:F1}M 评估耗时={evalMs:F0}ms "
            + $"拒绝[覆盖全透明={_dbgEvalEmpty} 无候选胜出={_dbgHasBestFalse} 有候选但无增益={_dbgEvalNoGain}] "
            + $"内容尺度={ContentScale():F1}px 画布minDim={Math.Min(_imgW, _imgH)} 可用图元={_appliedShapes.Count}");
        _dbgFrames = _dbgSteps = _dbgNull = _dbgEvals = _dbgPx = _dbgEvalTicks = 0;
        _dbgEvalEmpty = _dbgEvalNoGain = _dbgHasBestFalse = 0;
    }

    /// <summary>
    /// 内容尺度：可见像素到最近透明边界的平均距离（见 <see cref="BuildEdgeDistanceMap"/>）。
    /// </summary>
    /// <remarks>
    /// 它是"内容自身有多粗"的度量：细线/小字约 1-3px，大片实心区域大得多。
    /// 没有 alpha 的图（<c>_edgeDistMap == null</c>）返回 0，表示"不可用、沿用画布尺度"。
    /// </remarks>
    private float ContentScale()
    {
        if (_edgeDistMap == null || _originalAlpha == null) return 0f;
        int threshold = Settings.AlphaThreshold;
        double sum = 0;
        long n = 0;
        for (int i = 0; i < _imgW * _imgH; i++)
        {
            if (_originalAlpha[i] < threshold) continue;
            sum += _edgeDistMap[i];
            n++;
        }
        return n > 0 ? (float)(sum / n) : 0f;
    }

    private string _phaseDebugName => _inPrecisionMode ? "precision" : "initial";

    private void BuildEdgeDistanceMap()
    {
        if (_originalAlpha == null) { _edgeDistMap = null; return; }
        int n = _imgW * _imgH;
        _edgeDistMap = new float[n];
        int threshold = Settings.AlphaThreshold;
        float maxDist = (float)Math.Sqrt(_imgW * _imgW + _imgH * _imgH);

        for (int i = 0; i < n; i++)
            _edgeDistMap[i] = _originalAlpha[i] >= threshold ? maxDist : 0f;

        for (int pass = 0; pass < 2; pass++)
        {
            for (int y = 0; y < _imgH; y++)
            {
                for (int x = 0; x < _imgW; x++)
                {
                    int idx = y * _imgW + x;
                    float minD = _edgeDistMap[idx];
                    if (y > 0) minD = Math.Min(minD, _edgeDistMap[(y - 1) * _imgW + x] + 1);
                    if (x > 0) minD = Math.Min(minD, _edgeDistMap[y * _imgW + (x - 1)] + 1);
                    if (y > 0 && x > 0) minD = Math.Min(minD, _edgeDistMap[(y - 1) * _imgW + (x - 1)] + 1.414f);
                    if (y > 0 && x < _imgW - 1) minD = Math.Min(minD, _edgeDistMap[(y - 1) * _imgW + (x + 1)] + 1.414f);
                    _edgeDistMap[idx] = minD;
                }
            }
            for (int y = _imgH - 1; y >= 0; y--)
            {
                for (int x = _imgW - 1; x >= 0; x--)
                {
                    int idx = y * _imgW + x;
                    float minD = _edgeDistMap[idx];
                    if (y < _imgH - 1) minD = Math.Min(minD, _edgeDistMap[(y + 1) * _imgW + x] + 1);
                    if (x < _imgW - 1) minD = Math.Min(minD, _edgeDistMap[y * _imgW + (x + 1)] + 1);
                    if (y < _imgH - 1 && x < _imgW - 1) minD = Math.Min(minD, _edgeDistMap[(y + 1) * _imgW + (x + 1)] + 1.414f);
                    if (y < _imgH - 1 && x > 0) minD = Math.Min(minD, _edgeDistMap[(y + 1) * _imgW + (x - 1)] + 1.414f);
                    _edgeDistMap[idx] = minD;
                }
            }
        }
    }

    private bool ShapeOverlapsTransparent(ShapeData shape)
    {
        if (_originalAlpha == null || _edgeDistMap == null) return false;
        int threshold = Settings.AlphaThreshold;
        var (x0, y0, x1, y1) = GetBounds(shape);
        int transparentHits = 0, totalHits = 0;
        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                if (!IsInsideShape(x + 0.5, y + 0.5, shape)) continue;
                totalHits++;
                if (_originalAlpha[y * _imgW + x] < threshold) transparentHits++;
            }
        }
        return totalHits > 0 && (double)transparentHits / totalHits > 0.05;
    }

    private float GetEdgeDistanceAt(double x, double y)
    {
        if (_edgeDistMap == null) return float.MaxValue;
        int ix = Math.Clamp((int)x, 0, _imgW - 1);
        int iy = Math.Clamp((int)y, 0, _imgH - 1);
        return _edgeDistMap[iy * _imgW + ix];
    }

    private double GetLocalGradientAngle(double x, double y)
    {
        if (_targetData == null) return _rng.NextDouble() * Math.PI;
        if (_imgW < 3 || _imgH < 3) return 0;
        int ix = Math.Clamp((int)x, 1, _imgW - 2);
        int iy = Math.Clamp((int)y, 1, _imgH - 2);
        double gx = 0, gy = 0;
        for (int dy = -1; dy <= 1; dy++)
        {
            for (int dx = -1; dx <= 1; dx++)
            {
                int off = ((iy + dy) * _imgW + (ix + dx)) * 4;
                double intensity = _targetData[off] * 0.114 + _targetData[off + 1] * 0.587 + _targetData[off + 2] * 0.299;
                gx += intensity * dx;
                gy += intensity * dy;
            }
        }
        if (gx * gx + gy * gy < 0.01) return _rng.NextDouble() * Math.PI;
        return Math.Atan2(gy, gx) + Math.PI / 2;
    }

    private void BuildErrorGrid()
    {
        if (_targetData == null || _currentData == null) return;
        int gs = _errorGridSize;
        int gw = (_imgW + gs - 1) / gs;
        int gh = (_imgH + gs - 1) / gs;
        // 复用数组，仅尺寸变化时才重新分配
        int needed = gw * gh;
        if (_errorGrid == null || _errorGrid.Length != needed)
            _errorGrid = new double[needed];
        _errorGridW = gw; _errorGridH = gh;

        var raster = new LayerRaster(_imgW, _imgH, _edgePadding, Settings);
        bool dual = Settings.UseDetail && raster.Dual;
        for (int gy = 0; gy < gh; gy++)
        {
            for (int gx = 0; gx < gw; gx++)
            {
                double sum = 0; int count = 0;
                int y0 = gy * gs, y1 = Math.Min((gy + 1) * gs, _imgH);
                int x0 = gx * gs, x1 = Math.Min((gx + 1) * gs, _imgW);
                for (int y = y0; y < y1; y++)
                {
                    for (int x = x0; x < x1; x++)
                    {
                        if (dual)
                        {
                            sum += raster.PreviewError(_originalTargetData!, _currentData, y * _imgW + x);
                            count++;
                            continue;
                        }
                        int off = (y * _imgW + x) * 4;
                        double dr = _targetData[off] - _currentData[off];
                        double dg = _targetData[off + 1] - _currentData[off + 1];
                        double db = _targetData[off + 2] - _currentData[off + 2];
                        sum += dr * dr + dg * dg + db * db; count++;
                    }
                }
                _errorGrid[gy * gw + gx] = count > 0 ? sum / count : 0;
            }
        }
        _errorGridDirty = false;
    }

    private (double x, double y) SampleWeightedPosition()
    {
        if (_errorGridDirty || _errorGrid == null) BuildErrorGrid();
        if (_errorGrid == null) return (_rng.NextDouble() * _imgW, _rng.NextDouble() * _imgH);
        double total = 0;
        for (int i = 0; i < _errorGrid.Length; i++) total += _errorGrid[i];
        if (total < 1) return (_rng.NextDouble() * _imgW, _rng.NextDouble() * _imgH);
        double r = _rng.NextDouble() * total; double acc = 0;
        for (int i = 0; i < _errorGrid.Length; i++)
        {
            acc += _errorGrid[i];
            if (acc >= r)
            {
                int gx = i % _errorGridW, gy = i / _errorGridW;
                double cx = (gx + _rng.NextDouble()) * _errorGridSize;
                double cy = (gy + _rng.NextDouble()) * _errorGridSize;
                return (Math.Clamp(cx, 0, _imgW - 1), Math.Clamp(cy, 0, _imgH - 1));
            }
        }
        return (_rng.NextDouble() * _imgW, _rng.NextDouble() * _imgH);
    }

    /// <summary>
    /// 按各区的 <see cref="RegionSpec.Weight"/> 抽一个区，再在区内均匀取点。
    /// 抽不中（权重之和 &lt; 1）返回 false，调用方回落到误差网格——这就是"倾斜而不饿死全局"。
    /// </summary>
    private bool TrySampleRegion(RegionSpec[] regions, out double x, out double y)
    {
        x = 0; y = 0;
        double r = _rng.NextDouble();
        double acc = 0;
        foreach (var reg in regions)
        {
            double w = Math.Clamp(reg.Weight, 0.0, 1.0);
            if (w <= 0) continue;
            acc += w;
            if (r < acc)
            {
                var box = reg.ToPixels(_imgW, _imgH);
                x = box.X + _rng.NextDouble() * box.Width;
                y = box.Y + _rng.NextDouble() * box.Height;
                return true;
            }
        }
        return false;
    }

    private void UpdateEnabledShapeCache()
    {
        _enabledShapeCount = 0;
        if (Settings.EnableCircle) _enabledShapeMap[_enabledShapeCount++] = 0;
        if (Settings.EnableEllipse) _enabledShapeMap[_enabledShapeCount++] = 1;
        if (Settings.EnableLine) _enabledShapeMap[_enabledShapeCount++] = 2;
    }

    private ShapeData? RandomShape()
    {
        if (_enabledShapeCount == 0) UpdateEnabledShapeCache();
        if (_enabledShapeCount == 0) return null;
        int typeIdx = _enabledShapeMap[_rng.Next(_enabledShapeCount)];
        double x, y;
        var phase = _phases != null ? _phases[_phaseIdx] : null;

        // 分区计划优先；没有计划时走旧路径（含像素 ROI），随机数消费顺序不变。
        if (phase != null && phase.Regions.Length > 0
            && TrySampleRegion(phase.Regions, out double rx, out double ry))
        {
            x = rx; y = ry;
        }
        else if (_inPrecisionMode && _precisionRoi.Width > 0)
        {
            x = _precisionRoi.X + _rng.NextDouble() * _precisionRoi.Width;
            y = _precisionRoi.Y + _rng.NextDouble() * _precisionRoi.Height;
        }
        else
        {
            var pos = SampleWeightedPosition();
            x = pos.x; y = pos.y;
        }
        double progress = _shapeCount / (double)Math.Max(1, Settings.MaxShapes);
        double sizeMult = 1.0 - progress * 0.55;
        double minDim = Math.Min(_imgW, _imgH);
        if (_inPrecisionMode) sizeMult *= 0.4;
        if (phase != null) sizeMult = Math.Max(0.12, sizeMult * phase.SizeScale);

        return typeIdx switch
        {
            0 => new ShapeData { Type = "circle", X = x, Y = y, Radius = Math.Max(2, (4 + _rng.NextDouble() * minDim * 0.2) * sizeMult) },
            1 => new ShapeData { Type = "ellipse", X = x, Y = y, Rx = Math.Max(2, (5 + _rng.NextDouble() * _imgW * 0.16) * sizeMult), Ry = Math.Max(2, (3 + _rng.NextDouble() * _imgH * 0.16) * sizeMult), Angle = _rng.NextDouble() * Math.PI },
            2 => new ShapeData { Type = "line", X = x, Y = y, Rx = Math.Max(4, (15 + _rng.NextDouble() * minDim * 0.35) * sizeMult), Ry = Math.Max(1, (1.5 + _rng.NextDouble() * 3) * sizeMult), Angle = GetLocalGradientAngle(x, y) },
            _ => null
        };
    }

    private ShapeData MutateShape(ShapeData s)
    {
        // 手动复制字段，避免 record with 的额外开销
        var n = new ShapeData { Type = s.Type, X = s.X, Y = s.Y, Radius = s.Radius, Rx = s.Rx, Ry = s.Ry, Angle = s.Angle, R = s.R, G = s.G, B = s.B, A = s.A };
        double posStr = 0.3, sizeStr = 0.3;
        switch (n.Type)
        {
            case "circle":
                n.X = Math.Clamp(n.X + (_rng.NextDouble() - 0.5) * n.Radius * posStr * 2, 0, _imgW);
                n.Y = Math.Clamp(n.Y + (_rng.NextDouble() - 0.5) * n.Radius * posStr * 2, 0, _imgH);
                n.Radius = Math.Max(2, n.Radius * (1 + (_rng.NextDouble() - 0.5) * sizeStr * 2));
                break;
            case "ellipse":
                n.X = Math.Clamp(n.X + (_rng.NextDouble() - 0.5) * n.Rx * posStr * 2, 0, _imgW);
                n.Y = Math.Clamp(n.Y + (_rng.NextDouble() - 0.5) * n.Ry * posStr * 2, 0, _imgH);
                n.Rx = Math.Max(2, n.Rx * (1 + (_rng.NextDouble() - 0.5) * sizeStr * 2));
                n.Ry = Math.Max(2, n.Ry * (1 + (_rng.NextDouble() - 0.5) * sizeStr * 2));
                n.Angle += (_rng.NextDouble() - 0.5) * 0.8;
                break;
            case "line":
                n.X = Math.Clamp(n.X + (_rng.NextDouble() - 0.5) * n.Rx * posStr * 2, 0, _imgW);
                n.Y = Math.Clamp(n.Y + (_rng.NextDouble() - 0.5) * n.Ry * posStr * 2, 0, _imgH);
                n.Rx = Math.Max(5, n.Rx * (1 + (_rng.NextDouble() - 0.5) * sizeStr * 2));
                n.Ry = Math.Max(1, n.Ry * (1 + (_rng.NextDouble() - 0.5) * 0.5));
                n.Angle += (_rng.NextDouble() - 0.5) * 0.6;
                break;
        }
        return n;
    }

    internal bool IsInsideShape(double px, double py, ShapeData s)
    {
        double dx, dy, cosA, sinA, lx, ly;
        switch (s.Type)
        {
            case "circle":
                dx = px - s.X; dy = py - s.Y;
                return dx * dx + dy * dy <= s.Radius * s.Radius;
            case "ellipse":
            case "line":
                dx = px - s.X; dy = py - s.Y;
                cosA = Math.Cos(s.Angle); sinA = Math.Sin(s.Angle);
                lx = dx * cosA + dy * sinA; ly = -dx * sinA + dy * cosA;
                double rx2 = s.Rx * s.Rx, ry2 = s.Ry * s.Ry;
                return rx2 >= 1 && ry2 >= 1 && (lx * lx) / rx2 + (ly * ly) / ry2 <= 1;
        }
        return false;
    }

    /// <summary>
    /// 内核权重 g(q)，q = (u/A)² + (v/B)²。
    /// <para><c>hard</c>：q≤1 返回 1，否则 0 —— 与 <see cref="IsInsideShape"/> 完全等价，
    /// 乘 1.0 不改变任何浮点结果，所以旧路径逐位不变。</para>
    /// <para><c>cone</c>：q≥1 返回 0，否则 1−q（线性衰减，边缘连续）。</para>
    /// </summary>
    internal double WeightAt(double px, double py, ShapeData s)
    {
        bool cone = string.Equals(Settings.KernelId, "cone", StringComparison.OrdinalIgnoreCase);
        if (!cone) return IsInsideShape(px, py, s) ? 1.0 : 0.0;

        double dx = px - s.X, dy = py - s.Y;
        double q;
        switch (s.Type)
        {
            case "circle":
                q = (dx * dx + dy * dy) / (s.Radius * s.Radius);
                break;
            case "ellipse":
            case "line":
                {
                    double cosA = Math.Cos(s.Angle), sinA = Math.Sin(s.Angle);
                    double lx = dx * cosA + dy * sinA, ly = -dx * sinA + dy * cosA;
                    double rx2 = s.Rx * s.Rx, ry2 = s.Ry * s.Ry;
                    if (rx2 < 1 || ry2 < 1) return 0.0;
                    q = (lx * lx) / rx2 + (ly * ly) / ry2;
                    break;
                }
            default:
                return 0.0;
        }
        return q >= 1.0 ? 0.0 : 1.0 - q;
    }

    internal (int x0, int y0, int x1, int y1) GetBounds(ShapeData s, bool clamp = true)
    {
        int x0, y0, x1, y1;
        switch (s.Type)
        {
            case "circle":
                x0 = (int)(s.X - s.Radius); y0 = (int)(s.Y - s.Radius);
                x1 = (int)Math.Ceiling(s.X + s.Radius); y1 = (int)Math.Ceiling(s.Y + s.Radius);
                break;
            case "ellipse":
            case "line":
                {
                    double cosA = Math.Abs(Math.Cos(s.Angle)), sinA = Math.Abs(Math.Sin(s.Angle));
                    double bw = s.Rx * cosA + s.Ry * sinA, bh = s.Rx * sinA + s.Ry * cosA;
                    x0 = (int)(s.X - bw); y0 = (int)(s.Y - bh);
                    x1 = (int)Math.Ceiling(s.X + bw); y1 = (int)Math.Ceiling(s.Y + bh);
                    break;
                }
            default:
                x0 = 0; y0 = 0; x1 = 0; y1 = 0; break;
        }
        if (clamp)
        {
            x0 = Math.Max(0, x0); y0 = Math.Max(0, y0);
            x1 = Math.Min(_imgW, x1); y1 = Math.Min(_imgH, y1);
        }
        return (x0, y0, x1, y1);
    }

    private bool EvaluateShape(ShapeData shape, out EvalResult result)
    {
        result = default;
        // cone 内核的闭式解与硬边不是同一套（见 EvaluateShapeCone），显式分流。
        // hard 走下面的原路径，逐位不变。
        if (string.Equals(Settings.KernelId, "cone", StringComparison.OrdinalIgnoreCase))
            return EvaluateShapeCone(shape, out result);

        if (_targetData == null || _currentData == null) return false;
        var (x0, y0, x1, y1) = GetBounds(shape);
        if (x1 <= x0 || y1 <= y0) return false;

        long dbgT0 = FitDebug ? Stopwatch.GetTimestamp() : 0;
        if (FitDebug) { _dbgEvals++; _dbgPx += (long)(x1 - x0) * (y1 - y0); }

        int alphaThreshold = Settings.PreserveTransparency ? Settings.AlphaThreshold : 0;
        double N = 0;
        double sumTR = 0, sumTG = 0, sumTB = 0;
        double sumCR = 0, sumCG = 0, sumCB = 0;
        double sumCRCR = 0, sumCGCG = 0, sumCBCB = 0;
        double sumTRCR = 0, sumTGCG = 0, sumTBCB = 0;
        double oldSSD = 0;

        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                int off = (y * _imgW + x) * 4;
                if (alphaThreshold > 0)
                {
                    int origAlpha = _originalAlpha?[y * _imgW + x] ?? 255;
                    if (origAlpha < alphaThreshold) continue;
                }
                double tB = _targetData[off], tG = _targetData[off + 1], tR = _targetData[off + 2];
                double cB = _currentData[off], cG = _currentData[off + 1], cR = _currentData[off + 2];
                double dr = tR - cR, dg = tG - cG, db = tB - cB;
                oldSSD += dr * dr + dg * dg + db * db;
                double w = WeightAt(x + 0.5, y + 0.5, shape);
                if (w > 0)
                {
                    // 注意：这里**不加权**。闭式解的目标是最终 SSD（无权重），
                    // 内核 g 只出现在"渲染预测"里（见第二遍）。把 w 当回归权重会
                    // 让 α 偏向弱覆盖区，实测让 cone 的 TotalError 差 5 倍。
                    N++;
                    sumTR += tR; sumTG += tG; sumTB += tB;
                    sumCR += cR; sumCG += cG; sumCB += cB;
                    sumCRCR += cR * cR; sumCGCG += cG * cG; sumCBCB += cB * cB;
                    sumTRCR += tR * cR; sumTGCG += tG * cG; sumTBCB += tB * cB;
                }
            }
        }

        if (N < 1) { if (FitDebug) _dbgEvalEmpty++; DbgEvalEnd(dbgT0); return false; }
        double invN = 1.0 / N;
        int sR = (int)Math.Round(sumTR * invN), sG = (int)Math.Round(sumTG * invN), sB = (int)Math.Round(sumTB * invN);

        double numAlpha = sR * (sumTR - sumCR) - (sumTRCR - sumCRCR) + sG * (sumTG - sumCG) - (sumTGCG - sumCGCG) + sB * (sumTB - sumCB) - (sumTBCB - sumCBCB);
        double denAlpha = N * sR * sR - 2 * sR * sumCR + sumCRCR + N * sG * sG - 2 * sG * sumCG + sumCGCG + N * sB * sB - 2 * sB * sumCB + sumCBCB;
        double alpha = denAlpha > 0.001 ? numAlpha / denAlpha : 0.5;
        alpha = Math.Clamp(alpha, 0.01, 0.99);

        if (alpha > 0.01)
        {
            double invAN = 1.0 / (alpha * N);
            sR = Math.Clamp((int)Math.Round((sumTR - (1 - alpha) * sumCR) * invAN), 0, 255);
            sG = Math.Clamp((int)Math.Round((sumTG - (1 - alpha) * sumCG) * invAN), 0, 255);
            sB = Math.Clamp((int)Math.Round((sumTB - (1 - alpha) * sumCB) * invAN), 0, 255);
        }

        numAlpha = sR * (sumTR - sumCR) - (sumTRCR - sumCRCR) + sG * (sumTG - sumCG) - (sumTGCG - sumCGCG) + sB * (sumTB - sumCB) - (sumTBCB - sumCBCB);
        denAlpha = N * sR * sR - 2 * sR * sumCR + sumCRCR + N * sG * sG - 2 * sG * sumCG + sumCGCG + N * sB * sB - 2 * sB * sumCB + sumCBCB;
        alpha = denAlpha > 0.001 ? numAlpha / denAlpha : alpha;
        alpha = Math.Clamp(alpha, 0.01, 0.99);

        if (alpha > 0.01)
        {
            double invAN2 = 1.0 / (alpha * N);
            sR = Math.Clamp((int)Math.Round((sumTR - (1 - alpha) * sumCR) * invAN2), 0, 255);
            sG = Math.Clamp((int)Math.Round((sumTG - (1 - alpha) * sumCG) * invAN2), 0, 255);
            sB = Math.Clamp((int)Math.Round((sumTB - (1 - alpha) * sumCB) * invAN2), 0, 255);
        }

        double newSSD = 0;
        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                int off = (y * _imgW + x) * 4;
                // 与第一遍对称：透明区不参与误差统计；少了这句，透明像素只进 newSSD 不进 oldSSD（棘轮）
                if (alphaThreshold > 0)
                {
                    int origAlpha2 = _originalAlpha?[y * _imgW + x] ?? 255;
                    if (origAlpha2 < alphaThreshold) continue;
                }
                double tB2 = _targetData[off], tG2 = _targetData[off + 1], tR2 = _targetData[off + 2];
                double cB2 = _currentData[off], cG2 = _currentData[off + 1], cR2 = _currentData[off + 2];
                double w2 = WeightAt(x + 0.5, y + 0.5, shape);
                if (w2 > 0)
                {
                    double aw = alpha * w2;   // hard: w2≡1 → aw 与 alpha 完全相同
                    double nR = Math.Round(cR2 + aw * (sR - cR2));
                    double nG = Math.Round(cG2 + aw * (sG - cG2));
                    double nB = Math.Round(cB2 + aw * (sB - cB2));
                    double dr = tR2 - nR, dg = tG2 - nG, db = tB2 - nB;
                    newSSD += dr * dr + dg * dg + db * db;
                }
                else
                {
                    double dr = tR2 - cR2, dg = tG2 - cG2, db = tB2 - cB2;
                    newSSD += dr * dr + dg * dg + db * db;
                }
            }
        }

        shape.R = sR; shape.G = sG; shape.B = sB; shape.A = alpha;
        double newTotal = _totalError - oldSSD + newSSD;
        result = new EvalResult { Shape = shape, NewTotalSSD = newTotal, Improvement = oldSSD - newSSD };
        return true;
    }

    /// <summary>
    /// cone 内核的闭式解。与硬边路径的区别：目标函数是
    /// <c>Σ (t − c − α·g·(s−c))²</c>，g 必须同时进**矩**（g、g²）和**渲染预测**，
    /// 否则解出来的 α 与真实渲染不符。
    /// <para>数学照搬 <c>KernelLab/Fitter.cs</c> 的 <c>EvaluateSingle</c>（那段是盲测 32.77 dB 的实现）。</para>
    /// </summary>
    private bool EvaluateShapeCone(ShapeData shape, out EvalResult result)
    {
        result = default;
        if (_targetData == null || _currentData == null) return false;
        var (x0, y0, x1, y1) = GetBounds(shape);
        if (x1 <= x0 || y1 <= y0) return false;

        int alphaThreshold = Settings.PreserveTransparency ? Settings.AlphaThreshold : 0;

        double sgg = 0;
        double sgdR = 0, sgdG = 0, sgdB = 0;
        double sggCR = 0, sggCG = 0, sggCB = 0;
        double sggCRR = 0, sggCGG = 0, sggCBB = 0;
        double sgCdR = 0, sgCdG = 0, sgCdB = 0;
        double sd2R = 0, sd2G = 0, sd2B = 0;
        double oldBBox = 0;

        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                int off = (y * _imgW + x) * 4;
                if (alphaThreshold > 0)
                {
                    int oa = _originalAlpha?[y * _imgW + x] ?? 255;
                    if (oa < alphaThreshold) continue;
                }
                double cb = _currentData[off], cg = _currentData[off + 1], cr = _currentData[off + 2];
                double tb = _targetData[off], tg = _targetData[off + 1], tr = _targetData[off + 2];
                double db = tb - cb, dg = tg - cg, dr = tr - cr;
                oldBBox += db * db + dg * dg + dr * dr;

                double g = WeightAt(x + 0.5, y + 0.5, shape);
                if (g <= 1e-6) continue;

                double g2 = g * g;
                sd2R += dr * dr; sd2G += dg * dg; sd2B += db * db;
                sgg += g2;
                sgdR += g * dr; sgdG += g * dg; sgdB += g * db;
                sggCR += g2 * cr; sggCG += g2 * cg; sggCB += g2 * cb;
                sggCRR += g2 * cr * cr; sggCGG += g2 * cg * cg; sggCBB += g2 * cb * cb;
                sgCdR += g * cr * dr; sgCdG += g * cg * dg; sgCdB += g * cb * db;
            }
        }

        if (sgg < 1e-9) return false;
        double sd2In = sd2R + sd2G + sd2B;
        if (sd2In <= 0) return false;

        double sggCC = sggCRR + sggCGG + sggCBB;
        double A = (sggCR * sgdR + sggCG * sgdG + sggCB * sgdB) / sgg;
        double B = (sggCR * sggCR + sggCG * sggCG + sggCB * sggCB) / sgg;
        double Sd = sgCdR + sgCdG + sgCdB;
        double den = sggCC - B;
        double alpha = Math.Abs(den) > 1e-9 ? (A - Sd) / den : 0.5;
        alpha = Math.Clamp(alpha, 0.01, 0.99);

        (double r, double g, double b) SolveColor(double a)
            => ((sgdR + sggCR * a) / (sgg * a),
                (sgdG + sggCG * a) / (sgg * a),
                (sgdB + sggCB * a) / (sgg * a));

        double SolveAlpha(double r, double g, double b, double fallback)
        {
            double num = r * sgdR - sgCdR + g * sgdG - sgCdG + b * sgdB - sgCdB;
            double dd = r * r * sgg - 2 * r * sggCR + sggCRR
                      + g * g * sgg - 2 * g * sggCG + sggCGG
                      + b * b * sgg - 2 * b * sggCB + sggCBB;
            return dd > 1e-9 ? num / dd : fallback;
        }

        static (double r, double g, double b) ClampColor(double r, double g, double b)
            => (Math.Clamp(Math.Round(r), 0, 255), Math.Clamp(Math.Round(g), 0, 255),
                Math.Clamp(Math.Round(b), 0, 255));

        var (cr0, cg0, cb0) = SolveColor(alpha);
        var (sR, sG, sB) = ClampColor(cr0, cg0, cb0);
        alpha = SolveAlpha(sR, sG, sB, alpha);
        alpha = Math.Clamp(alpha, 0.01, 0.99);
        var (cr1, cg1, cb1) = SolveColor(alpha);
        (sR, sG, sB) = ClampColor(cr1, cg1, cb1);

        shape.R = (int)sR; shape.G = (int)sG; shape.B = (int)sB; shape.A = alpha;

        // 第二遍：**按与 ApplyShape 完全相同的取整方式**预测 newSSD。
        // 实验台的 Chan() 用的是连续公式，不带逐通道取整；把它搬过来会和真实渲染
        // 差半个灰度级，累积后 _totalError 的增量记账就漂了（实测出现负总误差）。
        // 硬边路径本来就是"二遍 + 取整"，cone 也必须一样，预测才能和渲染逐位对齐。
        double newSSD = 0;
        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                int off2 = (y * _imgW + x) * 4;
                if (alphaThreshold > 0)
                {
                    int oa2 = _originalAlpha?[y * _imgW + x] ?? 255;
                    if (oa2 < alphaThreshold) continue;
                }
                double tb2 = _targetData[off2], tg2 = _targetData[off2 + 1], tr2 = _targetData[off2 + 2];
                double cb2 = _currentData[off2], cg2 = _currentData[off2 + 1], cr2 = _currentData[off2 + 2];

                double g2 = WeightAt(x + 0.5, y + 0.5, shape);
                if (g2 <= 0)
                {
                    double d0b = tb2 - cb2, d0g = tg2 - cg2, d0r = tr2 - cr2;
                    newSSD += d0b * d0b + d0g * d0g + d0r * d0r;
                    continue;
                }
                double aw = alpha * g2;
                double nb2 = Math.Round(cb2 + aw * (sB - cb2));
                double ng2 = Math.Round(cg2 + aw * (sG - cg2));
                double nr2 = Math.Round(cr2 + aw * (sR - cr2));
                double ddb = tb2 - nb2, ddg = tg2 - ng2, ddr = tr2 - nr2;
                newSSD += ddb * ddb + ddg * ddg + ddr * ddr;
            }
        }

        if (oldBBox - newSSD <= 0) return false;

        result = new EvalResult { Shape = shape, NewTotalSSD = _totalError - oldBBox + newSSD, Improvement = oldBBox - newSSD };
        return true;
    }

    private void ApplyShape(ShapeData shape)
    {
        if (_currentData == null) return;
        var (x0, y0, x1, y1) = GetBounds(shape);
        double a = shape.A;
        int sr = shape.R, sg = shape.G, sb = shape.B;

        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                double w3 = WeightAt(x + 0.5, y + 0.5, shape);
                if (w3 > 0)
                {
                    double aw = a * w3;
                    int off = (y * _imgW + x) * 4;
                    _currentData[off] = (byte)Math.Round(_currentData[off] + aw * (sb - _currentData[off]));
                    _currentData[off + 1] = (byte)Math.Round(_currentData[off + 1] + aw * (sg - _currentData[off + 1]));
                    _currentData[off + 2] = (byte)Math.Round(_currentData[off + 2] + aw * (sr - _currentData[off + 2]));
                }
            }
        }
        // 只重算这个图元覆盖到的网格单元。原先这里是 `_errorGridDirty = true`，
        // 导致下一个候选到来时 BuildErrorGrid() 要把整图重扫一遍（O(整图)，串行），
        // 实测占 14% 墙钟且把并行度按住。改成增量后数值完全一致。
        RefreshErrorGridFor(x0, y0, x1, y1);
    }

    /// <summary>增量刷新误差网格：只重算 [x0,x1)×[y0,y1) 覆盖到的单元。</summary>
    private void RefreshErrorGridFor(int x0, int y0, int x1, int y1)
    {
        if (_errorGrid == null || _errorGridW <= 0 || _errorGridDirty)
        {
            _errorGridDirty = true;      // 还没有网格（或整个已脏）→ 交给全量重建
            return;
        }
        x0 = Math.Max(0, x0); y0 = Math.Max(0, y0);
        x1 = Math.Min(_imgW, x1); y1 = Math.Min(_imgH, y1);
        if (x1 <= x0 || y1 <= y0) return;

        int gs = _errorGridSize;
        int gx0 = Math.Max(0, x0 / gs), gx1 = Math.Min(_errorGridW - 1, (x1 - 1) / gs);
        int gy0 = Math.Max(0, y0 / gs), gy1 = Math.Min(_errorGridH - 1, (y1 - 1) / gs);

        for (int gy = gy0; gy <= gy1; gy++)
            for (int gx = gx0; gx <= gx1; gx++)
            {
                int cx0 = gx * gs, cx1 = Math.Min(cx0 + gs, _imgW);
                int cy0 = gy * gs, cy1 = Math.Min(cy0 + gs, _imgH);
                double sum = 0; int count = 0;
                for (int y = cy0; y < cy1; y++)
                    for (int x = cx0; x < cx1; x++)
                    {
                        int off = (y * _imgW + x) * 4;
                        double dr = _targetData![off] - _currentData![off];
                        double dg = _targetData[off + 1] - _currentData[off + 1];
                        double db = _targetData[off + 2] - _currentData[off + 2];
                        sum += dr * dr + dg * dg + db * db;
                        count++;
                    }
                _errorGrid[gy * _errorGridW + gx] = count > 0 ? sum / count : 0;
            }
    }

    private ShapeData? TryClassicShape()
    {
        int numCandidates = Settings.Candidates;
        EvalResult bestResult = default;
        bool hasBest = false;
        double bestSSD = double.MaxValue;

        for (int i = 0; i < numCandidates; i++)
        {
            var shape = RandomShape();
            if (shape == null) continue;

            if (Settings.EdgeAwareMode)
            {
                float edgeDist = GetEdgeDistanceAt(shape.X, shape.Y);
                double maxRadius = Math.Max(3, edgeDist * 0.8);
                if (shape.Type == "circle" && shape.Radius > maxRadius)
                    shape.Radius = maxRadius;
                else if (shape.Type == "line")
                {
                    double lineMaxLen = Math.Max(3, edgeDist * 2.5);
                    if (shape.Rx > lineMaxLen) shape.Rx = lineMaxLen;
                }
                else if (shape.Type == "ellipse")
                {
                    if (shape.Rx > maxRadius) shape.Rx = maxRadius;
                    if (shape.Ry > maxRadius) shape.Ry = maxRadius;
                }
            }

            if (!EvaluateShape(shape, out var result)) continue;
            if (Settings.EdgeAwareMode && ShapeOverlapsTransparent(result.Shape)) continue;
            if (result.NewTotalSSD < bestSSD)
            {
                bestSSD = result.NewTotalSSD;
                bestResult = result;
                hasBest = true;
            }
        }

        if (!hasBest || bestResult.Shape == null || bestSSD >= _totalError)
        {
            if (FitDebug)
            {
                if (!hasBest) _dbgHasBestFalse++; else _dbgEvalNoGain++;
            }
            return null;
        }

        for (int j = 0; j < 16; j++)
        {
            var mutated = MutateShape(bestResult.Shape!);
            if (Settings.EdgeAwareMode)
            {
                float edgeDist = GetEdgeDistanceAt(mutated.X, mutated.Y);
                double maxRadius = Math.Max(3, edgeDist * 0.8);
                if (mutated.Type == "circle" && mutated.Radius > maxRadius)
                    mutated.Radius = maxRadius;
                else if (mutated.Type == "line")
                {
                    double lineMaxLen = Math.Max(3, edgeDist * 2.5);
                    if (mutated.Rx > lineMaxLen) mutated.Rx = lineMaxLen;
                }
                else if (mutated.Type == "ellipse")
                {
                    if (mutated.Rx > maxRadius) mutated.Rx = maxRadius;
                    if (mutated.Ry > maxRadius) mutated.Ry = maxRadius;
                }
            }
            if (!EvaluateShape(mutated, out var refined)) continue;
            if (Settings.EdgeAwareMode && ShapeOverlapsTransparent(refined.Shape)) continue;
            if (refined.NewTotalSSD < bestSSD)
            {
                bestSSD = refined.NewTotalSSD;
                bestResult = refined;
            }
        }

        if (bestSSD < _totalError)
        {
            ApplyShape(bestResult.Shape!);
            _totalError = bestSSD;
            return bestResult.Shape;
        }
        return null;
    }

    private static double ComputeTotalSSD(byte[] td, byte[] cd, int w, int h, byte[]? alphaMask, int alphaThreshold)
    {
        double sum = 0; int n = w * h;
        for (int i = 0; i < n; i++)
        {
            if (alphaThreshold > 0 && alphaMask != null && alphaMask[i] < alphaThreshold) continue;
            int off = i * 4;
            double dr = td[off] - cd[off], dg = td[off + 1] - cd[off + 1], db = td[off + 2] - cd[off + 2];
            sum += dr * dr + dg * dg + db * db;
        }
        return sum;
    }

    private static byte[] BitmapToBytes(Bitmap bmp)
    {
        var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var bytes = new byte[data.Stride * data.Height];
        Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
        bmp.UnlockBits(data);
        return bytes;
    }

    private static void BytesToBitmap(byte[] bytes, Bitmap bmp)
    {
        var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        Marshal.Copy(bytes, 0, data.Scan0, bytes.Length);
        bmp.UnlockBits(data);
    }

    #endregion

    public void Dispose()
    {
        _running = false;
        _cts?.Cancel();
        _targetImage?.Dispose();
        _currentImage?.Dispose();
        _targetImage = _currentImage = null;
    }
}

public class FittingSettings
{
    public int MaxShapes { get; set; } = 500;
    public int Candidates { get; set; } = 64;
    public int Speed { get; set; } = 5;
    public double ReserveRatio { get; set; } = 20;
    public bool EnableCircle { get; set; } = true;
    public bool EnableEllipse { get; set; } = true;
    public bool EnableLine { get; set; } = true;
    public bool PreserveTransparency { get; set; }
    public int BgColorIndex { get; set; }
    public int AlphaThreshold { get; set; } = 128;
    public bool EdgeAwareMode { get; set; }
    public double ScaleFactor { get; set; }
    // 黑白交替底色：拟合过程中周期性切换黑底/白底，避免同色区域无法拟合
    public bool UseAlternateBg { get; set; } = false;
    public int AlternateInterval { get; set; } = 30;
    // 图像分辨率：UseCustomMaxDim=false 时用 MaxDim（0=原始分辨率，受 4096 硬上限保护）；true 时用原图百分比
    public int MaxDim { get; set; } = 500;
    public bool UseCustomMaxDim { get; set; } = false;
    public int MaxDimPercent { get; set; } = 100;

    /// <summary>随机种子。null = 每次不同（旧行为）；给值 = 结果可复现（黄金测试/并行验证用）。</summary>
    public int? Seed { get; set; }

    /// <summary>
    /// 图元内核。<c>hard</c>（契约默认）为二值覆盖，<c>aa</c> 估计椭圆像素覆盖率，
    /// <c>cone</c> 使用权重 1−q 衰减。经典搜索只支持 hard 和 cone。
    /// </summary>
    public string KernelId { get; set; } = "hard";

    /// <summary>核心声明参数的取值（键见 FitCapabilities.Params）。host 原样透传。</summary>
    public Dictionary<string, string> Extra { get; set; } = new();

    /// <summary>Independent settings for a modal editor. Region definitions are copied as well.</summary>
    public FittingSettings Copy()
    {
        var copy = (FittingSettings)MemberwiseClone();
        copy.Extra = Extra == null ? new() : new(Extra);
        copy.Regions = Regions?.Select(r => new RegionSpec
        {
            Name = r.Name, X = r.X, Y = r.Y, W = r.W, H = r.H, Share = r.Share,
            Weight = r.Weight, SizeScale = r.SizeScale
        }).ToList();
        return copy;
    }

    internal bool UseDetail => Extra == null || !Extra.TryGetValue("strategy", out var mode) || mode != "classic";

    internal void ResolveKernel()
    {
        Extra ??= new();
        if (Extra.TryGetValue("kernel", out string? kernel) && !string.IsNullOrWhiteSpace(kernel))
            KernelId = kernel;
        KernelId = KernelId?.ToLowerInvariant() switch
        {
            "cone" => "cone",
            "aa" when UseDetail => "aa",
            _ => "hard"
        };
    }

    /// <summary>
    /// 分区拟合计划。非空时引擎自己按「全局 → 各独占区 → 倾斜区 → 修复」跑完，
    /// 不再需要外部接力；为空时行为与旧版完全一致（两阶段仍由调用方驱动）。
    /// </summary>
    public List<RegionSpec>? Regions { get; set; }

    /// <summary>留给「修复」阶段的预算比例（0~0.6）。分区会从别处挪预算，需要它兜底。</summary>
    public double RepairShare { get; set; }
}

/// <summary>
/// 一个分区（视觉重点，例如眼部）。
/// 坐标是**归一化**的 0..1，与拟合分辨率解耦：手量出来的像素框一旦换 MaxDim 就全部作废，
/// 所以固化进核心的必须是比例而不是像素。
/// </summary>
public sealed class RegionSpec
{
    public string Name { get; set; } = "region";
    public double X { get; set; }
    public double Y { get; set; }
    public double W { get; set; }
    public double H { get; set; }

    /// <summary>候选落进本区的概率（0~1）。不足 1 的部分回落到误差网格，避免把全局饿死。</summary>
    public double Weight { get; set; } = 0.6;

    /// <summary>本区独占的预算比例（0 = 不独占，只做倾斜）。</summary>
    public double Share { get; set; }

    /// <summary>本阶段的图元尺寸倍率（&lt;1 = 更小的图元，用于细节）。</summary>
    public double SizeScale { get; set; } = 0.5;

    public Rectangle ToPixels(int w, int h) => new(
        Math.Clamp((int)Math.Round(X * w), 0, Math.Max(0, w - 1)),
        Math.Clamp((int)Math.Round(Y * h), 0, Math.Max(0, h - 1)),
        Math.Max(1, (int)Math.Round(W * w)),
        Math.Max(1, (int)Math.Round(H * h)));
}

public enum GiaProjectType { UiControl, AssetGroup }
