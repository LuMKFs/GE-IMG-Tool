using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using GE_IMG_Tool.Services;
using Brush = System.Windows.Media.Brush;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;

namespace GE_IMG_Tool.Controls;

/// <summary>
/// WPF 自定义预览画布。复刻原 WinForms previewBox 的全部渲染逻辑：
/// 网格 / GIA 画布边界 / 安全框 / 原点十字 / 单图&分屏视图 / ROI 框选 / 缩放平移。
/// </summary>
public class PreviewCanvas : FrameworkElement
{
    // GIA 世界坐标系常量
    private const float BASE_W = 1600f;
    private const float BASE_H = 900f;
    private const float SAFETY_RATIO = 0.7f;
    private const float GIA_SAFE_W = BASE_W * SAFETY_RATIO;
    private const float GIA_SAFE_H = BASE_H * SAFETY_RATIO;

    public enum PreviewMode { Source, Result, Overlay }

    #region 依赖属性

    public static readonly DependencyProperty SourceImageProperty =
        DependencyProperty.Register(nameof(SourceImage), typeof(Bitmap), typeof(PreviewCanvas),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ResultImageProperty =
        DependencyProperty.Register(nameof(ResultImage), typeof(Bitmap), typeof(PreviewCanvas),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty EngineProperty =
        DependencyProperty.Register(nameof(Engine), typeof(FittingEngine), typeof(PreviewCanvas),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ModeProperty =
        DependencyProperty.Register(nameof(Mode), typeof(PreviewMode), typeof(PreviewCanvas),
            new FrameworkPropertyMetadata(PreviewMode.Result, FrameworkPropertyMetadataOptions.AffectsRender, OnModeChanged));

    public Bitmap? SourceImage
    {
        get => (Bitmap?)GetValue(SourceImageProperty);
        set => SetValue(SourceImageProperty, value);
    }

    public Bitmap? ResultImage
    {
        get => (Bitmap?)GetValue(ResultImageProperty);
        set => SetValue(ResultImageProperty, value);
    }

    public FittingEngine? Engine
    {
        get => (FittingEngine?)GetValue(EngineProperty);
        set => SetValue(EngineProperty, value);
    }

    public PreviewMode Mode
    {
        get => (PreviewMode)GetValue(ModeProperty);
        set => SetValue(ModeProperty, value);
    }

    /// <summary>AI 框选的"扫过"进度 0→1。用动画驱动它，于是框选在界面上是划出来的，而不是突然出现。</summary>
    public static readonly DependencyProperty AiRoiRevealProperty =
        DependencyProperty.Register(nameof(AiRoiReveal), typeof(double), typeof(PreviewCanvas),
            new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public double AiRoiReveal
    {
        get => (double)GetValue(AiRoiRevealProperty);
        set => SetValue(AiRoiRevealProperty, value);
    }

    /// <summary>AI 正在这块区域上干活时的呼吸系数 0→1（0 表示不呼吸）。</summary>
    public static readonly DependencyProperty AiRoiGlowProperty =
        DependencyProperty.Register(nameof(AiRoiGlow), typeof(double), typeof(PreviewCanvas),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public double AiRoiGlow
    {
        get => (double)GetValue(AiRoiGlowProperty);
        set => SetValue(AiRoiGlowProperty, value);
    }

    #endregion

    // 视图状态
    private float _zoom = 1.0f;
    private System.Drawing.PointF _pan = System.Drawing.PointF.Empty;
    private float _splitPosition = 0.5f;

    // 交互状态
    private bool _canvasDragging;
    private Point _canvasDragLast;
    private bool _splitDragging;
    private bool _selectingRoi;
    private Point _roiStart;
    private Point _roiEnd;

    // 缓存的 BitmapSource（避免每帧转换）
    private System.Windows.Media.ImageSource? _cachedSourceSrc;
    private Bitmap? _cachedSourceBmp;

    // 背景参考图
    private Bitmap? _backgroundImage;
    private float _backgroundOpacity = 0.5f;
    private bool _showBackground = true;
    private System.Windows.Media.ImageSource? _cachedBgSrc;

    // ── AI 可视化：AI 正在处理的图 + 它框选的区域 ──
    // 显示 AI 会话的图（而不是本地会话的图）是刻意的：旁观者要看到的是"AI 在看什么"，
    // 否则框选画在别的图上，坐标再对也没有意义（方案 §11.8）。
    private Bitmap? _aiImage;
    private Bitmap? _aiSourceImage;
    private System.Windows.Media.ImageSource? _cachedAiSourceSrc;
    private Bitmap? _cachedAiSourceBmp;

    private System.Drawing.Rectangle _aiRoi = System.Drawing.Rectangle.Empty;
    private string? _aiRoiLabel;
    private bool _aiRoiActive;
    private int _aiRoiSrcW;
    private int _aiRoiSrcH;

    /// <summary>AI 结果图带的边缘补齐宽度（源图坐标下的像素）。</summary>
    private int _aiPad;

    public bool IsSelectingRoi
    {
        get => _selectingRoi;
        set
        {
            _selectingRoi = value;
            Cursor = value ? Cursors.Cross : null;
            InvalidateVisual();
        }
    }

    /// <summary>当 ROI 框选完成时触发，参数为图像坐标 ROI。</summary>
    public event Action<System.Drawing.Rectangle>? RoiSelected;

    /// <summary>缩放变化时触发，参数为缩放百分比。</summary>
    public event Action<float>? ZoomChanged;

    #region 背景参考图

    /// <summary>设置背景参考图片</summary>
    public void SetBackgroundImage(string path)
    {
        try
        {
            _backgroundImage?.Dispose();
            _backgroundImage = new Bitmap(path);
            _cachedBgSrc = null;
            _showBackground = true;
            InvalidateVisual();
        }
        catch { }
    }

    /// <summary>清除背景参考图片</summary>
    public void ClearBackgroundImage()
    {
        _backgroundImage?.Dispose();
        _backgroundImage = null;
        _cachedBgSrc = null;
        InvalidateVisual();
    }

    /// <summary>切换背景显示</summary>
    public void ToggleBackground()
    {
        _showBackground = !_showBackground;
        InvalidateVisual();
    }

    /// <summary>设置背景透明度 (0-1)</summary>
    public void SetBackgroundOpacity(float opacity)
    {
        _backgroundOpacity = Math.Clamp(opacity, 0f, 1f);
        InvalidateVisual();
    }

    /// <summary>是否已加载背景图</summary>
    public bool HasBackgroundImage => _backgroundImage != null;

    /// <summary>是否显示背景</summary>
    public bool IsBackgroundVisible => _showBackground && _backgroundImage != null;

    #endregion

    public PreviewCanvas()
    {
        ClipToBounds = true;
        Focusable = true;
        // 主题/强调色变了要重画（画布里的 ROI、安全框、分割线都跟着强调色走）
        App.AppearanceChanged += InvalidateVisual;
    }

    #region 坐标变换

    private float WorldToScreenX(float wx, double clientW)
        => (float)(clientW / 2.0 + (wx - BASE_W / 2f) * _zoom + _pan.X);

    private float WorldToScreenY(float wy, double clientH)
        => (float)(clientH / 2.0 - (wy - BASE_H / 2f) * _zoom + _pan.Y);

    private Rect GetCanvasScreenRect(double clientW, double clientH)
    {
        float left = WorldToScreenX(0, clientW);
        float top = WorldToScreenY(BASE_H, clientH);
        float right = WorldToScreenX(BASE_W, clientW);
        float bottom = WorldToScreenY(0, clientH);
        return new Rect(left, top, right - left, bottom - top);
    }

    private Rect GetSafeFrameScreenRect(double clientW, double clientH)
    {
        float safeX = (BASE_W - GIA_SAFE_W) / 2f;
        float safeY = (BASE_H - GIA_SAFE_H) / 2f;
        float left = WorldToScreenX(safeX, clientW);
        float top = WorldToScreenY(BASE_H - safeY, clientH);
        float right = WorldToScreenX(safeX + GIA_SAFE_W, clientW);
        float bottom = WorldToScreenY(safeY, clientH);
        return new Rect(left, top, right - left, bottom - top);
    }

    private RectF GetImageDestRect(int imgW, int imgH, double clientW, double clientH)
    {
        var engine = Engine;
        if (engine?.HasImage == true)
        {
            // The original bitmap is unscaled and unpadded. Base the shared viewport
            // on the fitted canvas even before the first result has been produced.
            return GetDestRectCore(engine.OriginalWidth, engine.OriginalHeight, engine.ImageWidth,
                engine.ImageHeight, engine.EdgePadding, useEngineScale: true, clientW, clientH);
        }

        return GetDestRectCore(imgW, imgH, imgW, imgH, 0, useEngineScale: false, clientW, clientH);
    }

    private Rect DrawBounds(RectF canvas, bool source)
    {
        var rect = new Rect(canvas.X, canvas.Y, canvas.Width, canvas.Height);
        if (source && Engine is { HasImage: true, EdgePadding: > 0 } engine)
            rect.Inflate(-canvas.Width * engine.EdgePadding / engine.ImageWidth,
                -canvas.Height * engine.EdgePadding / engine.ImageHeight);
        return rect;
    }

    /// <summary>
    /// 把"原图尺寸 + 绘制图尺寸 + 边缘补齐"换算成屏幕矩形。
    /// </summary>
    /// <remarks>
    /// 抽成显式参数是为了服务 AI 视图：那时画面来自 <b>AI 会话</b>，
    /// 与本地引擎里的图不是同一张，不能再从 <see cref="Engine"/> 取尺寸
    /// （取了就会把框选画在错误的位置）。
    /// </remarks>
    private RectF GetDestRectCore(int origW, int origH, int imgW, int imgH, int pad,
        bool useEngineScale, double clientW, double clientH)
    {
        if (origW <= 0 || origH <= 0) return new RectF(0, 0, 0, 0);

        var safeRect = GetSafeFrameScreenRect(clientW, clientH);
        double autoScaleScreen = Math.Min(safeRect.Width / origW, safeRect.Height / origH);
        double scale = autoScaleScreen;
        var engine = Engine;
        if (useEngineScale && engine != null && engine.Settings.ScaleFactor > 0)
        {
            double giaAutoScale = Math.Min(1120.0 / origW, 630.0 / origH);
            scale = (engine.Settings.ScaleFactor / giaAutoScale) * autoScaleScreen;
        }
        float fScale = (float)scale;
        float drawW = imgW * fScale;
        float drawH = imgH * fScale;
        float drawX = (float)(safeRect.X + (safeRect.Width - origW * fScale) / 2f - pad * fScale);
        float drawY = (float)(safeRect.Y + (safeRect.Height - origH * fScale) / 2f - pad * fScale);
        return new RectF(drawX, drawY, drawW, drawH);
    }

    /// <summary>AI 视图下画面与 ROI 的换算基准：源图尺寸 → 屏幕矩形（无边缘补齐）。</summary>
    private RectF GetAiDestRect(double clientW, double clientH)
    {
        var shown = _aiImage ?? _aiSourceImage;
        if (shown == null) return new RectF(0, 0, 0, 0);

        int srcW = _aiSourceImage?.Width ?? _aiRoiSrcW;
        int srcH = _aiSourceImage?.Height ?? _aiRoiSrcH;
        if (srcW <= 0 || srcH <= 0) { srcW = shown.Width; srcH = shown.Height; }

        // 结果图比源图大一圈（边缘感知补出来的边），pad 由命令台写在 result.json 里
        return GetDestRectCore(srcW, srcH, shown.Width, shown.Height, _aiPad, useEngineScale: false, clientW, clientH);
    }

    #endregion

    #region 渲染

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double clientW = ActualWidth;
        double clientH = ActualHeight;
        if (clientW <= 0 || clientH <= 0) return;

        // 背景
        dc.DrawRectangle(new SolidColorBrush(ThemeColors.CanvasBackground), null,
            new Rect(0, 0, clientW, clientH));

        DrawGrid(dc, clientW, clientH);

        // 背景参考图（必须在拟合图之前绘制，作为底层参考）
        DrawBackground(dc, clientW, clientH);

        if (_aiImage != null || _aiSourceImage != null)
        {
            // AI 操作期间：画面切换到 AI 会话的图，画布上的框选才有意义
            DrawAiView(dc, clientW, clientH);
        }
        else if (Mode == PreviewMode.Overlay && (SourceImage != null || ResultImage != null))
        {
            DrawSplitView(dc, clientW, clientH);
        }
        else
        {
            var img = Mode switch
            {
                PreviewMode.Source => SourceImage,
                PreviewMode.Result => ResultImage ?? SourceImage,
                _ => null
            };
            if (img != null)
                DrawSingleView(dc, clientW, clientH, img);
        }

        DrawCanvasBounds(dc, clientW, clientH);
        DrawOrigin(dc, clientW, clientH);
        DrawRoi(dc);
        DrawAiRoi(dc);
    }

    /// <summary>
    /// 画 AI 会话的图：<c>叠加</c>模式下左源图右结果（和本地会话的语义一致），否则只画结果。
    /// </summary>
    private void DrawAiView(DrawingContext dc, double clientW, double clientH)
    {
        var dest = GetAiDestRect(clientW, clientH);
        var rect = new Rect(dest.X, dest.Y, dest.Width, dest.Height);

        if (Mode == PreviewMode.Overlay && _aiSourceImage != null && _aiImage != null)
        {
            double splitX = rect.X + rect.Width * _splitPosition;

            var left = GetAiImageSource(_aiSourceImage, isSource: true);
            if (left != null)
            {
                dc.PushClip(new RectangleGeometry(new Rect(0, 0, splitX, clientH)));
                dc.DrawImage(left, rect);
                dc.Pop();
            }
            var right = GetAiImageSource(_aiImage, isSource: false);
            if (right != null)
            {
                dc.PushClip(new RectangleGeometry(new Rect(splitX, 0, clientW - splitX, clientH)));
                dc.DrawImage(right, rect);
                dc.Pop();
            }

            var splitPen = new Pen(new SolidColorBrush(ThemeColors.Accent), 2);
            splitPen.Freeze();
            dc.DrawLine(splitPen, new Point(splitX, 0), new Point(splitX, clientH));
            DrawText(dc, "源图", rect.X + 4, rect.Y + 2, 9,
                System.Windows.Media.Color.FromArgb(180, 255, 255, 255));
            DrawText(dc, "AI 拟合", rect.Right - 46, rect.Y + 2, 9,
                System.Windows.Media.Color.FromArgb(180, 255, 255, 255));
            return;
        }

        var shown = _aiImage ?? _aiSourceImage;
        var src = GetAiImageSource(shown!, isSource: ReferenceEquals(shown, _aiSourceImage));
        if (src != null) dc.DrawImage(src, rect);

        DrawText(dc, _aiImage != null ? "AI 拟合结果" : "AI 源图", rect.X + 4, rect.Y + 2, 9,
            System.Windows.Media.Color.FromArgb(180, 255, 255, 255));
    }

    private void DrawBackground(DrawingContext dc, double clientW, double clientH)
    {
        if (_backgroundImage == null || !_showBackground) return;

        // 背景参考图属于本地会话；AI 画面是另一码事，叠在一起只会让框选难以辨认
        if (HasAiImage) return;

        var canvasRect = GetCanvasScreenRect(clientW, clientH);
        if (_cachedBgSrc == null)
        {
            _cachedBgSrc = Converters.BitmapToSourceConverter.ToBitmapSource(_backgroundImage);
        }

        // 按原比例在 1600x900 画布范围内显示
        double imgW = _backgroundImage.Width;
        double imgH = _backgroundImage.Height;
        double scale = Math.Min(canvasRect.Width / imgW, canvasRect.Height / imgH);
        double drawW = imgW * scale;
        double drawH = imgH * scale;
        double drawX = canvasRect.X + (canvasRect.Width - drawW) / 2;
        double drawY = canvasRect.Y + (canvasRect.Height - drawH) / 2;

        dc.PushOpacity(_backgroundOpacity);
        dc.DrawImage(_cachedBgSrc, new Rect(drawX, drawY, drawW, drawH));
        dc.Pop();
    }

    private void DrawGrid(DrawingContext dc, double clientW, double clientH)
    {
        float step = 50f * _zoom;
        if (step < 10) return;
        if (step < 15) step *= (float)Math.Ceiling(15 / step);

        var pen = new Pen(new SolidColorBrush(ThemeColors.CanvasGrid), 0.5);
        pen.Freeze();

        double ox = clientW / 2.0 + _pan.X;
        double oy = clientH / 2.0 + _pan.Y;
        double startX = ox % step;
        double startY = oy % step;

        for (double x = startX; x < clientW; x += step)
            dc.DrawLine(pen, new Point(x, 0), new Point(x, clientH));
        for (double y = startY; y < clientH; y += step)
            dc.DrawLine(pen, new Point(0, y), new Point(clientW, y));
    }

    private void DrawSingleView(DrawingContext dc, double clientW, double clientH, Bitmap img)
    {
        var refImg = ResultImage ?? SourceImage ?? img;
        var destRect = GetImageDestRect(refImg.Width, refImg.Height, clientW, clientH);
        var src = GetCachedSource(img);
        if (src != null)
        {
            dc.DrawImage(src, DrawBounds(destRect, img == SourceImage));
        }
    }

    private void DrawSplitView(DrawingContext dc, double clientW, double clientH)
    {
        var refImg = ResultImage ?? SourceImage;
        if (refImg == null) return;
        var destRect = GetImageDestRect(refImg.Width, refImg.Height, clientW, clientH);
        double splitX = destRect.X + destRect.Width * _splitPosition;

        // 左半：原图
        if (SourceImage != null)
        {
            var src = GetCachedSource(SourceImage);
            if (src != null)
            {
                dc.PushClip(new RectangleGeometry(new Rect(0, 0, splitX, clientH)));
                dc.DrawImage(src, DrawBounds(destRect, true));
                dc.Pop();
            }
        }

        // 右半：结果
        if (ResultImage != null)
        {
            var src = GetCachedSource(ResultImage);
            if (src != null)
            {
                dc.PushClip(new RectangleGeometry(new Rect(splitX, 0, clientW - splitX, clientH)));
                dc.DrawImage(src, new Rect(destRect.X, destRect.Y, destRect.Width, destRect.Height));
                dc.Pop();
            }
        }

        // 分割线
        var splitPen = new Pen(new SolidColorBrush(ThemeColors.Accent), 2);
        splitPen.Freeze();
        dc.DrawLine(splitPen, new Point(splitX, 0), new Point(splitX, clientH));

        // 拖动手柄
        double handleH = 40;
        double handleY = clientH / 2 - handleH / 2;
        var handleRect = new Rect(splitX - 6, handleY, 12, handleH);
        dc.DrawRoundedRectangle(new SolidColorBrush(ThemeColors.Accent),
            null, handleRect, 4, 4);

        // 标签
        DrawText(dc, "原图", destRect.X + 4, destRect.Y + 2, 9,
            System.Windows.Media.Color.FromArgb(180, 255, 255, 255));
        DrawText(dc, "拟合", destRect.Right - 30, destRect.Y + 2, 9,
            System.Windows.Media.Color.FromArgb(180, 255, 255, 255));
    }

    private void DrawCanvasBounds(DrawingContext dc, double clientW, double clientH)
    {
        var fullRect = GetCanvasScreenRect(clientW, clientH);

        // 画布虚线框
        var fullPen = CreateDashedPen(System.Windows.Media.Color.FromRgb(100, 100, 100), 0.75, new[] { 2.0, 2.0 });
        dc.DrawRectangle(null, fullPen, fullRect);

        DrawText(dc, $"画布 {BASE_W:F0}×{BASE_H:F0}",
            fullRect.X + 4, fullRect.Y + 2, 8,
            System.Windows.Media.Color.FromArgb(100, 150, 150, 150));

        // 安全框
        var safeRect = GetSafeFrameScreenRect(clientW, clientH);
        var safePen = CreateDashedPen(ThemeColors.Accent, 1.5, new[] { 4.0, 2.0 });
        dc.DrawRectangle(null, safePen, safeRect);

        DrawText(dc, $"安全框 {GIA_SAFE_W:F0}×{GIA_SAFE_H:F0} (70%)",
            safeRect.X + 4, safeRect.Y + 2, 8,
            ThemeColors.WithAlpha(ThemeColors.Accent, 80));
    }

    private void DrawOrigin(DrawingContext dc, double clientW, double clientH)
    {
        double cx = WorldToScreenX(BASE_W / 2f, clientW);
        double cy = WorldToScreenY(BASE_H / 2f, clientH);

        var pen = CreateDashedPen(System.Windows.Media.Color.FromArgb(60, 255, 255, 255), 0.75, new[] { 2.0, 2.0 });
        dc.DrawLine(pen, new Point(cx - 12, cy), new Point(cx + 12, cy));
        dc.DrawLine(pen, new Point(cx, cy - 12), new Point(cx, cy + 12));

        DrawText(dc, "(800,450)", cx + 4, cy + 2, 8,
            System.Windows.Media.Color.FromArgb(100, 200, 200, 200), "Consolas");
    }

    private void DrawRoi(DrawingContext dc)
    {
        // 正在框选的临时 ROI
        if (_selectingRoi && _roiStart != _roiEnd)
        {
            double rx1 = Math.Min(_roiStart.X, _roiEnd.X);
            double ry1 = Math.Min(_roiStart.Y, _roiEnd.Y);
            double rx2 = Math.Max(_roiStart.X, _roiEnd.X);
            double ry2 = Math.Max(_roiStart.Y, _roiEnd.Y);
            var rect = new Rect(rx1, ry1, rx2 - rx1, ry2 - ry1);

            dc.DrawRectangle(new SolidColorBrush(ThemeColors.WithAlpha(ThemeColors.CanvasPrecision, 40)),
                CreateDashedPen(ThemeColors.CanvasPrecision, 2, new[] { 4.0, 2.0 }),
                rect);
        }

        // 已设置的 ROI（框选完成后持续显示，不依赖 InPrecisionMode）
        if (!_selectingRoi && Engine != null)
        {
            var roi = Engine.PrecisionRoi;
            if (roi.Width > 0 && roi.Height > 0)
            {
                var refImg = ResultImage ?? SourceImage;
                if (refImg != null)
                {
                    var destRect = GetImageDestRect(refImg.Width, refImg.Height, ActualWidth, ActualHeight);
                    float scaleX = destRect.Width / Math.Max(1, Engine.ImageWidth);
                    float scaleY = destRect.Height / Math.Max(1, Engine.ImageHeight);
                    double sx = destRect.X + roi.X * scaleX;
                    double sy = destRect.Y + roi.Y * scaleY;
                    double sw = roi.Width * scaleX;
                    double sh = roi.Height * scaleY;

                    var color = Engine.InPrecisionMode
                        ? ThemeColors.WithAlpha(ThemeColors.Accent, 25)
                        : ThemeColors.WithAlpha(ThemeColors.CanvasPrecision, 30);
                    var borderColor = Engine.InPrecisionMode
                        ? ThemeColors.Accent
                        : ThemeColors.CanvasPrecision;

                    dc.DrawRectangle(new SolidColorBrush(color),
                        CreateDashedPen(borderColor, 2, new[] { 4.0, 2.0 }),
                        new Rect(sx, sy, sw, sh));
                }
            }
        }
    }

    #endregion

    #region AI 可视化

    /// <summary>
    /// 切换右侧显示的图。<paramref name="result"/> 为 null 时只显示源图（AI 还没拟合出东西）。
    /// </summary>
    /// <remarks>
    /// 只做显示，不碰引擎、不碰本地会话——AI 的会话与界面的会话是两套状态，
    /// 界面这边只是"切个画面给人看"（方案 §11.8）。
    /// </remarks>
    public void SetAiImage(Bitmap? result, Bitmap? source, int pad = 0)
    {
        _aiPad = result != null ? Math.Max(0, pad) : 0;

        if (!ReferenceEquals(_aiImage, result))
        {
            _aiImage?.Dispose();
            _aiImage = result;
        }
        if (!ReferenceEquals(_aiSourceImage, source))
        {
            _aiSourceImage?.Dispose();
            _aiSourceImage = source;
            _cachedAiSourceSrc = null;
            _cachedAiSourceBmp = null;
        }
        InvalidateVisual();
    }

    /// <summary>撤掉 AI 画面，回到本地会话的预览。</summary>
    public void ClearAiImage() => SetAiImage(null, null);

    /// <summary>AI 结果图的边缘补齐宽度，供界面判断是否需要重设画面。</summary>
    public int AiPad => _aiPad;

    /// <summary>
    /// 把 AI 画面放大到填满画布（只调缩放，不变换坐标系）。
    /// </summary>
    /// <remarks>
    /// AI 会话的图不是 GIA 画布布局，按世界坐标默认缩放着看会偏小；
    /// 旁观时"看得清"比"看到画布关系"重要，所以切到 AI 视图时放大一次。
    /// 安全框此时会溢出一部分——它仍在正确位置，只是不再全部可见。
    /// </remarks>
    public void FitAiImageToWindow()
    {
        var dest = GetAiDestRect(ActualWidth, ActualHeight);
        if (dest.Width <= 0 || dest.Height <= 0) return;

        double k = Math.Min(ActualWidth * 0.94 / dest.Width, ActualHeight * 0.94 / dest.Height);
        if (k <= 1.05) return;   // 已经够大就别再放大

        _zoom = Math.Clamp(_zoom * (float)k, 0.1f, 20f);
        _pan = System.Drawing.PointF.Empty;
        InvalidateVisual();
        ZoomChanged?.Invoke(_zoom);
    }

    /// <summary>是否正在显示 AI 的画面。</summary>
    public bool HasAiImage => _aiImage != null || _aiSourceImage != null;

    /// <summary>
    /// 画出 AI 框选的区域。<paramref name="roi"/> 为空矩形表示清除。
    /// 坐标是<b>源图像素</b>，与 <c>region *</c> 命令同一套。
    /// </summary>
    /// <param name="active">AI 正在这块区域上拟合/优化 → 呼吸高亮。</param>
    public void SetAiRoi(System.Drawing.Rectangle roi, string? label, bool active, int srcW, int srcH)
    {
        bool isNew = roi != _aiRoi
                     || !string.Equals(label, _aiRoiLabel, StringComparison.Ordinal)
                     || srcW != _aiRoiSrcW || srcH != _aiRoiSrcH;

        _aiRoi = roi;
        _aiRoiLabel = label;
        _aiRoiSrcW = srcW;
        _aiRoiSrcH = srcH;

        if (roi.Width <= 0 || roi.Height <= 0)
        {
            BeginAnimation(AiRoiGlowProperty, null);
            AiRoiGlow = 0;
            InvalidateVisual();
            return;
        }

        if (isNew)
        {
            // 划出来的过程本身就是信息：告诉旁观者"AI 刚刚把注意力放到这块"
            BeginAnimation(AiRoiRevealProperty, null);
            AiRoiReveal = 0;
            BeginAnimation(AiRoiRevealProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(520))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
        }

        SetAiRoiPulse(active);
        InvalidateVisual();
    }

    public void ClearAiRoi() => SetAiRoi(System.Drawing.Rectangle.Empty, null, false, 0, 0);

    private void SetAiRoiPulse(bool active)
    {
        if (active == _aiRoiActive) return;
        _aiRoiActive = active;

        if (!active)
        {
            BeginAnimation(AiRoiGlowProperty, null);
            AiRoiGlow = 0;
            return;
        }

        BeginAnimation(AiRoiGlowProperty, new DoubleAnimation(0.30, 1.0, TimeSpan.FromMilliseconds(1000))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
        });
    }

    private void DrawAiRoi(DrawingContext dc)
    {
        if (_aiRoi.Width <= 0 || _aiRoi.Height <= 0) return;
        if (!HasAiImage) return;

        var dest = GetAiDestRect(ActualWidth, ActualHeight);
        if (dest.Width <= 0 || dest.Height <= 0) return;

        int srcW = _aiSourceImage?.Width ?? _aiRoiSrcW;
        if (srcW <= 0) return;

        double scale = dest.Width / srcW;
        double x = dest.X + _aiRoi.X * scale;
        double y = dest.Y + _aiRoi.Y * scale;
        double w = _aiRoi.Width * scale;
        double h = _aiRoi.Height * scale;

        var baseColor = _aiRoiActive
            ? ThemeColors.CanvasPrecision     // 正在这块上干活
            : ThemeColors.Accent;    // 只是框着
        byte fillAlpha = (byte)(_aiRoiActive ? 26 + 18 * AiRoiGlow : 20);

        double reveal = Math.Clamp(AiRoiReveal, 0, 1);
        var full = new Rect(x, y, w, h);
        var revealed = new Rect(x, y, Math.Max(0.5, w * reveal), h);

        dc.DrawRectangle(
            new SolidColorBrush(System.Windows.Media.Color.FromArgb(fillAlpha, baseColor.R, baseColor.G, baseColor.B)),
            null, revealed);

        var pen = new Pen(new SolidColorBrush(baseColor), 1.6);
        pen.Freeze();
        dc.PushClip(new RectangleGeometry(revealed));
        dc.DrawRectangle(null, pen, full);
        dc.Pop();

        // 扫描前沿：一条亮线跟着 reveal 走，读起来就是"正在框选"
        if (reveal < 1)
        {
            var edgePen = new Pen(new SolidColorBrush(System.Windows.Media.Color.FromArgb(220, 255, 255, 255)), 1.2);
            edgePen.Freeze();
            double ex = x + w * reveal;
            dc.DrawLine(edgePen, new Point(ex, y), new Point(ex, y + h));
        }

        // 四角标记：让框读起来像"选框"而不是普通矩形
        double arm = Math.Min(16, Math.Min(w, h) / 3);
        var cornerPen = new Pen(new SolidColorBrush(baseColor), 2.4);
        cornerPen.Freeze();
        foreach (var (cx, cy, dx, dy) in new (double, double, double, double)[]
                 {
                     (full.Left, full.Top, 1, 1),
                     (full.Right, full.Top, -1, 1),
                     (full.Left, full.Bottom, 1, -1),
                     (full.Right, full.Bottom, -1, -1),
                 })
        {
            dc.DrawLine(cornerPen, new Point(cx, cy), new Point(cx + arm * dx, cy));
            dc.DrawLine(cornerPen, new Point(cx, cy), new Point(cx, cy + arm * dy));
        }

        DrawAiRoiLabel(dc, full, baseColor);
    }

    /// <summary>框选标签：区域名 + 坐标 + 尺寸，直接标在框边上。</summary>
    private void DrawAiRoiLabel(DrawingContext dc, Rect rect, System.Windows.Media.Color color)
    {
        var text = string.IsNullOrWhiteSpace(_aiRoiLabel) ? "区域" : _aiRoiLabel!;
        text += _aiRoiActive ? "  AI 处理中" : "";
        text += $"   {_aiRoi.X},{_aiRoi.Y}  {_aiRoi.Width}×{_aiRoi.Height}";

        double size = 10.5;
        var formatted = new FormattedText(
            text, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface("Microsoft YaHei UI"), size,
            new SolidColorBrush(System.Windows.Media.Color.FromRgb(255, 255, 255)),
            VisualTreeHelper.GetDpi(this).PixelsPerDip);

        double padX = 6, padY = 3;
        double boxW = formatted.Width + padX * 2;
        double boxH = formatted.Height + padY * 2;

        // 默认贴在框的左上外侧；顶到画布上边就翻到框内，避免被裁掉
        double bx = rect.X;
        double by = rect.Y - boxH - 3;
        if (by < 2) by = rect.Y + 3;
        if (bx + boxW > ActualWidth - 2) bx = Math.Max(2, ActualWidth - boxW - 2);

        var boxRect = new Rect(bx, by, boxW, boxH);
        dc.DrawRoundedRectangle(
            new SolidColorBrush(System.Windows.Media.Color.FromArgb(210, 20, 20, 20)),
            new Pen(new SolidColorBrush(color), 1), boxRect, 3, 3);
        dc.DrawText(formatted, new Point(bx + padX, by + padY));
    }

    #endregion

    #region 辅助绘制

    /// <summary>AI 画面的 ImageSource。源图不变可缓存；结果图内容会变，每次重新转换。</summary>
    private System.Windows.Media.ImageSource? GetAiImageSource(Bitmap bmp, bool isSource)
    {
        if (!isSource)
            return Converters.BitmapToSourceConverter.ToBitmapSource(bmp);

        if (_cachedAiSourceBmp == bmp && _cachedAiSourceSrc != null) return _cachedAiSourceSrc;

        var src = Converters.BitmapToSourceConverter.ToBitmapSource(bmp);
        _cachedAiSourceBmp = bmp;
        _cachedAiSourceSrc = src;
        return src;
    }

    private System.Windows.Media.ImageSource? GetCachedSource(Bitmap bmp)
    {
        // SourceImage 不变，使用缓存
        if (bmp == SourceImage && _cachedSourceBmp == bmp && _cachedSourceSrc != null)
            return _cachedSourceSrc;

        // ResultImage 内容会变化（同一对象引用但像素更新），不缓存，每次重新转换
        var src = Converters.BitmapToSourceConverter.ToBitmapSource(bmp);
        if (bmp == SourceImage)
        {
            _cachedSourceBmp = bmp;
            _cachedSourceSrc = src;
        }
        return src;
    }

    private static Pen CreateDashedPen(System.Windows.Media.Color color, double thickness, double[] dashArray)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        var pen = new Pen(brush, thickness)
        {
            DashStyle = new System.Windows.Media.DashStyle(dashArray, 0)
        };
        pen.Freeze();
        return pen;
    }

    private void DrawText(DrawingContext dc, string text, double x, double y, double size,
        System.Windows.Media.Color color, string fontFamily = "Microsoft YaHei UI")
    {
        var formatted = new FormattedText(
            text,
            System.Globalization.CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            new Typeface(fontFamily),
            size,
            new SolidColorBrush(color),
            VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(formatted, new Point(x, y));
    }

    #endregion

    #region 鼠标交互

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        var p = e.GetPosition(this);
        float oldZoom = _zoom;
        float factor = e.Delta > 0 ? 1.15f : 1f / 1.15f;
        _zoom = Math.Clamp(_zoom * factor, 0.1f, 20f);

        float zoomRatio = _zoom / oldZoom;
        _pan = new System.Drawing.PointF(
            (float)(p.X - (p.X - _pan.X) * zoomRatio),
            (float)(p.Y - (p.Y - _pan.Y) * zoomRatio));

        InvalidateVisual();
        ZoomChanged?.Invoke(_zoom);
        e.Handled = true;
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        _canvasDragging = true;
        _canvasDragLast = e.GetPosition(this);
        CaptureMouse();
        Cursor = Cursors.SizeAll;
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var p = e.GetPosition(this);

        if (_selectingRoi && e.LeftButton == MouseButtonState.Pressed)
        {
            _roiEnd = p;
            InvalidateVisual();
            return;
        }

        if (_splitDragging)
        {
            var refImg = ResultImage ?? SourceImage;
            if (refImg != null)
            {
                var destRect = GetImageDestRect(refImg.Width, refImg.Height, ActualWidth, ActualHeight);
                _splitPosition = (float)Math.Clamp((p.X - destRect.X) / destRect.Width, 0.02, 0.98);
                InvalidateVisual();
            }
            return;
        }

        if (_canvasDragging)
        {
            _pan = new System.Drawing.PointF(
                _pan.X + (float)(p.X - _canvasDragLast.X),
                _pan.Y + (float)(p.Y - _canvasDragLast.Y));
            _canvasDragLast = p;
            InvalidateVisual();
            return;
        }

        // 光标提示
        if (Mode == PreviewMode.Overlay && IsOnSplitHandle(p))
            Cursor = Cursors.SizeWE;
        else if (!_canvasDragging)
            Cursor = _selectingRoi ? Cursors.Cross : null;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        var p = e.GetPosition(this);

        if (_selectingRoi)
        {
            _roiEnd = p;
            _selectingRoi = false;
            Cursor = null;
            ReleaseMouseCapture();

            var refImg = ResultImage ?? SourceImage;
            if (refImg != null && Engine != null)
            {
                var destRect = GetImageDestRect(refImg.Width, refImg.Height, ActualWidth, ActualHeight);
                var roi = Engine.ScreenRectToImageRect(
                    new System.Drawing.Point((int)_roiStart.X, (int)_roiStart.Y),
                    new System.Drawing.Point((int)_roiEnd.X, (int)_roiEnd.Y),
                    _zoom, _pan, (int)ActualWidth, (int)ActualHeight,
                    new RectangleF(destRect.X, destRect.Y, destRect.Width, destRect.Height));
                if (roi.Width >= 8 && roi.Height >= 8)
                {
                    Engine.SetPrecisionRoi(roi);
                    RoiSelected?.Invoke(roi);
                }
            }
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (_splitDragging)
        {
            _splitDragging = false;
            ReleaseMouseCapture();
            e.Handled = true;
            return;
        }
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonUp(e);
        if (_canvasDragging)
        {
            _canvasDragging = false;
            Cursor = null;
            ReleaseMouseCapture();
            e.Handled = true;
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        // 双击适配窗口（通过点击次数判断）
        if (e.ClickCount >= 2 && !_selectingRoi && !_splitDragging)
        {
            FitToWindow();
            e.Handled = true;
            return;
        }

        var p = e.GetPosition(this);

        if (_selectingRoi)
        {
            _roiStart = p;
            _roiEnd = p;
            CaptureMouse();
            e.Handled = true;
            return;
        }

        if (Mode == PreviewMode.Overlay && IsOnSplitHandle(p))
        {
            _splitDragging = true;
            CaptureMouse();
            e.Handled = true;
            return;
        }
    }

    private bool IsOnSplitHandle(Point p)
    {
        if (Mode != PreviewMode.Overlay) return false;
        var refImg = ResultImage ?? SourceImage;
        if (refImg == null) return false;
        var destRect = GetImageDestRect(refImg.Width, refImg.Height, ActualWidth, ActualHeight);
        double splitX = destRect.X + destRect.Width * _splitPosition;
        return Math.Abs(p.X - splitX) < 8;
    }

    #endregion

    #region 公共方法

    public void FitToWindow()
    {
        // 布局未就绪时延迟到尺寸可用后再缩放，避免图片一进来显示原始分辨率
        if (ActualWidth <= 0 || ActualHeight <= 0)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (ActualWidth > 0 && ActualHeight > 0) FitToWindow();
            }), System.Windows.Threading.DispatcherPriority.Loaded);
            return;
        }
        _zoom = Math.Min((float)ActualWidth / BASE_W, (float)ActualHeight / BASE_H);
        _pan = System.Drawing.PointF.Empty;
        InvalidateVisual();
        ZoomChanged?.Invoke(_zoom);
    }

    public void ResetView()
    {
        _zoom = 1.0f;
        _pan = System.Drawing.PointF.Empty;
        _splitPosition = 0.5f;
        InvalidateVisual();
        ZoomChanged?.Invoke(_zoom);
    }

    public void ZoomIn()
    {
        _zoom = Math.Clamp(_zoom * 1.2f, 0.1f, 20f);
        InvalidateVisual();
        ZoomChanged?.Invoke(_zoom);
    }

    public void ZoomOut()
    {
        _zoom = Math.Clamp(_zoom / 1.2f, 0.1f, 20f);
        InvalidateVisual();
        ZoomChanged?.Invoke(_zoom);
    }

    public void SetMode(PreviewMode mode)
    {
        Mode = mode;
    }

    private static void OnModeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is PreviewCanvas c) c.InvalidateVisual();
    }

    #endregion
}

/// <summary>GDI RectangleF 的轻量替代（避免在 WPF 中引入 System.Drawing.Common 的 RectangleF）。</summary>
internal readonly struct RectF
{
    public readonly float X, Y, Width, Height;
    public RectF(float x, float y, float w, float h) { X = x; Y = y; Width = w; Height = h; }
    public float Right => X + Width;
    public float Bottom => Y + Height;
}
