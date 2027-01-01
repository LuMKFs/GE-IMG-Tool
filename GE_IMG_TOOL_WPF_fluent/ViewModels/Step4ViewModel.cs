using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GE_IMG_Tool.Services;
using GE_IMG_Tool.Views;

namespace GE_IMG_Tool.ViewModels;

public partial class Step4ViewModel : ObservableObject
{
    private readonly SharedState _state;

    [ObservableProperty]
    private string _objectName = "我的项目";

    [ObservableProperty]
    private decimal _objectIdStart = 1073741843m;

    [ObservableProperty]
    private int _objectTypeIndex; // 0 = UiControl, 1 = AssetGroup

    [ObservableProperty]
    private bool _isUiControl = true;

    [ObservableProperty]
    private bool _isAssetGroup;

    [ObservableProperty]
    private int _groupPackSize = 500;

    [ObservableProperty]
    private string _infoText = string.Empty;

    [ObservableProperty]
    private string _mappingText = string.Empty;

    [ObservableProperty]
    private string _mappingDetail = string.Empty;

    [ObservableProperty]
    private BitmapSource? _previewSource;

    [ObservableProperty]
    private bool _isTaskRunning;

    [ObservableProperty]
    private string _taskStatus = string.Empty;

    [ObservableProperty]
    private string _taskDetail = string.Empty;

    [ObservableProperty]
    private int _taskProgress;

    /// <summary>对象缩放比例（0=自动，>0=自定义），由滑块百分比换算</summary>
    [ObservableProperty]
    private double _scaleFactor;

    /// <summary>缩放百分比滑块（10~200，100=原始大小），导出时换算为 ScaleFactor</summary>
    [ObservableProperty]
    private double _scalePercent = 100;

    /// <summary>索引同步状态显示（绿色勾 = 已同步）</summary>
    [ObservableProperty]
    private string _indexSyncText = "未同步";

    /// <summary>已创建索引数量显示</summary>
    [ObservableProperty]
    private string _indexCreatedText = "已创建 0 个索引";

    /// <summary>是否已完成导出（用于控制"回到首页"按钮）</summary>
    [ObservableProperty]
    private bool _isExported;

    /// <summary>
    /// Lua 侧绑定参数：图片控件模板索引（官方参数名 <c>controlPrefabIndex</c>）。
    /// 它们是**编辑器里才有**的东西，用户填一次就记住（存 LocalProfile）。
    /// </summary>
    [ObservableProperty]
    private int _luaImagePrefabId;

    /// <summary>Lua 侧绑定参数：图元用的圆形贴图资源 ID。</summary>
    [ObservableProperty]
    private int _luaCircleAssetId;

    /// <summary>
    /// 图元数据落地方式：<c>inline</c>（默认，自包含单文件）/ <c>external</c>（共用 geimg_pack.lua）/
    /// <c>off</c>（传统明文行）。与 ComboBox 三项一一对应，存 LocalProfile。
    /// </summary>
    [ObservableProperty]
    private string _luaPackMode = "inline";

    /// <summary>圆形贴图资源 ID：实验收通过的那份实机脚本（不可改）。</summary>
    private const int FixedCircleAssetId = 100002;

    /// <summary>导出的 Lua 文件名（不含扩展名）。</summary>
    private string _luaFileName = "geimg_render";

    /// <summary>true＝完整数据集；false＝只出一个 .lua。</summary>
    private bool _exportFullDataset = true;
    private bool _preciseGeometry = true;

    /// <summary>界面上的「紧凑编码(GPSS)」勾选框：取消 = off，勾上 = 上次选的内联/外置。</summary>
    public bool LuaUsePack
    {
        get => !string.Equals(LuaPackMode, "off", StringComparison.OrdinalIgnoreCase);
        set
        {
            string next = value
                ? (string.Equals(LuaPackMode, "off", StringComparison.OrdinalIgnoreCase) ? "inline" : LuaPackMode)
                : "off";
            if (!string.Equals(next, LuaPackMode, StringComparison.OrdinalIgnoreCase))
            {
                LuaPackMode = next;      // 生成器属性，自动通知
                OnPropertyChanged(nameof(LuaUsePack));
                OnPropertyChanged(nameof(PackHint));
                OnPropertyChanged(nameof(PackAdvice));
                OnPropertyChanged(nameof(PackAdviceLevel));
                OnPropertyChanged(nameof(PackBarCompressedPx));
                OnPropertyChanged(nameof(PackBarDecoderPx));
                OnPropertyChanged(nameof(PackBarSavedPx));
                OnPropertyChanged(nameof(PackBarOverflowPx));
                OnPropertyChanged(nameof(PackBarLegend));
            }
        }
    }

    // ── 数据压缩：体积预估与建议 ────────────────────────────────────────────
    // 系数来自 docs/gpss 的全语料实测（179 文件 / 56731 图元）：
    //   明文 45.65 字符/图元；GPSS base85 10.14 字符/图元（脚本里再加每行引号逗号 → 10.75）。
    private const double PipelineOverheadChars = 6400;    // 图头 + 渲染模板的固定开销
    private const double ScriptPackedCharsPerShape = 10.75; // 含每行引号逗号的紧凑包

    private static readonly int _crossoverShapes = LuaPackWriter.InlineCrossoverShapes();

    private string K(double v) => $"{v / 1024:F1}K";

    /// <summary>按当前图元数估算的数据级体积（Chars＝base85 字符，LegacyChars＝明文字符）。</summary>
    private PackStats? EstimatePack()
    {
        int n = _state.Engine.AppliedShapes.Count;
        if (n <= 0) return null;
        return new PackStats(n, 0,
            (int)(LuaPackWriter.PackedCharsPerShape * n),
            (int)(LuaPackWriter.LegacyCharsPerShape * n));
    }

    /// <summary>体积预估：整个 geimg_render.lua 有多大。</summary>
    public string PackHint
    {
        get
        {
            int n = _state.Engine.AppliedShapes.Count;
            if (n <= 0) return "还没有图元：先跑一次拟合，这里会算出预估体积。";
            double plain = PipelineOverheadChars + LuaPackWriter.LegacyCharsPerShape * n;
            double packed = PipelineOverheadChars + ScriptPackedCharsPerShape * n;
            double inlined = packed + LuaPackWriter.InlineDecoderBytes;
            if (!LuaUsePack)
                return $"预估脚本 {K(plain)} 字符（明文紧凑行，不需要解码器）";
            return $"预估脚本 内联 {K(inlined)} / 关闭压缩 {K(plain)} 字符"
                 + $"（数据部分约 {LuaPackWriter.LegacyCharsPerShape / LuaPackWriter.PackedCharsPerShape:F1}x，"
                 + $"其中解码器固定占 {K(LuaPackWriter.InlineDecoderBytes)}）";
        }
    }

    /// <summary>
    /// 压缩建议：把「该不该压」直接说出来，而不是让用户自己比两个数字。
    /// 规则与导出端完全一致（<see cref="LuaPackWriter.ShouldUseInline"/>），所以界面说的和导出的不会打架。
    /// </summary>
    public string PackAdvice
    {
        get
        {
            int n = _state.Engine.AppliedShapes.Count;
            var st = EstimatePack();
            if (st is null || n <= 0)
                return "还没有图元：跑完拟合这里会直接告诉你「该不该压缩」。";

            int net = LuaPackWriter.InlineNetSaving(st);
            double plain = PipelineOverheadChars + LuaPackWriter.LegacyCharsPerShape * n;
            double inlined = PipelineOverheadChars + ScriptPackedCharsPerShape * n + LuaPackWriter.InlineDecoderBytes;

            if (string.Equals(LuaPackMode, "off", StringComparison.OrdinalIgnoreCase))
            {
                return LuaPackWriter.ShouldUseInline(st)
                    ? $"当前：关闭压缩。按 {n} 个图元算，内联能省 {K(net)} 字符（{K(plain)} → {K(inlined)}），建议开启。"
                    : $"当前：关闭压缩 —— 对 {n} 个图元来说这是正确选择（内联会净亏 {K(-net)} 字符）。";
            }

            if (string.Equals(LuaPackMode, "external", StringComparison.OrdinalIgnoreCase))
                return $"外置解码器：脚本里只装数据（{K(PipelineOverheadChars + ScriptPackedCharsPerShape * n)}），"
                     + "解码器由同目录 geimg_pack.lua 提供；但沙箱里必须额外映射并挂上它（该模式尚未实机验证）。";

            if (LuaPackWriter.ShouldUseInline(st))
                return $"建议内联 ✅ {n} 个图元：数据 {st.LegacyChars:N0} → {st.Chars:N0} 字符，"
                     + $"扣掉解码器 {LuaPackWriter.InlineDecoderBytes:N0} 后净省 {net:N0}；脚本 {K(plain)} → {K(inlined)}。";

            return $"建议关闭压缩 ⚠ 只有 {n} 个图元：数据省下 {st.LegacyChars - st.Chars:N0} 字符，"
                 + $"但内联解码器固定占 {LuaPackWriter.InlineDecoderBytes:N0}，净亏 {-net:N0} 字符。"
                 + $"约需 {_crossoverShapes} 个图元才划算 —— 现在导出也会自动退回明文。";
        }
    }

    /// <summary>建议的语气，供界面着色：good / warn / none。</summary>
    public string PackAdviceLevel
    {
        get
        {
            var st = EstimatePack();
            if (st is null) return "none";
            if (string.Equals(LuaPackMode, "external", StringComparison.OrdinalIgnoreCase)) return "none";
            bool usePack = !string.Equals(LuaPackMode, "off", StringComparison.OrdinalIgnoreCase);
            bool worth = LuaPackWriter.ShouldUseInline(st);
            if (usePack == worth) return "good";     // 选的和该选的一致
            return "warn";                            // 选的与该选的不一致
        }
    }

    // ── 压缩效果小条形图 ────────────────────────────────────────────────
    // 把「明文总长」当成 100%：压缩数据 + 解码器 + 净省 三段按比例并排，
    // 图元太少时解码器那段会把净省吃光甚至溢出（溢出用红色显示），一眼看出值不值。
    private const double PackBarTotalPx = 238;

    private (double Compressed, double Decoder, double Saved, double Overflow) PackBarSegments()
    {
        var st = EstimatePack();
        if (st is null) return (0, 0, 0, 0);
        int legacy = Math.Max(1, st.LegacyChars);
        int packed = Math.Max(0, st.Chars);
        int decoder = LuaPackWriter.InlineDecoderBytes;
        int used = packed + decoder;
        int scale = Math.Max(legacy, used);          // 溢出时按 used 缩放，红色那段才看得见
        double Px(int chars) => PackBarTotalPx * chars / scale;
        return (Px(packed), Px(decoder), Px(Math.Max(0, legacy - used)), Px(Math.Max(0, used - legacy)));
    }

    public double PackBarCompressedPx => PackBarSegments().Compressed;
    public double PackBarDecoderPx => PackBarSegments().Decoder;
    public double PackBarSavedPx => PackBarSegments().Saved;
    public double PackBarOverflowPx => PackBarSegments().Overflow;
    public double PackBarWidth => PackBarTotalPx;

    /// <summary>条形图下方的数字图例。</summary>
    public string PackBarLegend
    {
        get
        {
            var st = EstimatePack();
            if (st is null) return "跑完拟合后显示：压缩数据 / 解码器 / 净省 三段的占比。";
            int net = LuaPackWriter.InlineNetSaving(st);
            return net >= 0
                ? $"压缩数据 {st.Chars:N0} ＋ 解码器 {LuaPackWriter.InlineDecoderBytes:N0} ＋ 净省 {net:N0} ＝ 明文 {st.LegacyChars:N0}"
                : $"压缩数据 {st.Chars:N0} ＋ 解码器 {LuaPackWriter.InlineDecoderBytes:N0} ＝ {-net:N0} 超出明文 {st.LegacyChars:N0}（红色那段就是白亏的）";
        }
    }

    /// <summary>导入教学是否展开。</summary>
    [ObservableProperty]
    private bool _showImportGuide;

    public string GuideToggleText => ShowImportGuide
        ? "收起导入步骤 ▴" : "第一次导入千星沙箱？看这五步 ▾";

    partial void OnShowImportGuideChanged(bool value) => OnPropertyChanged(nameof(GuideToggleText));

    private const uint BaseObjectId = 0x40000000u;

    public GiaProjectType ProjectType => ObjectTypeIndex == 0
        ? GiaProjectType.UiControl : GiaProjectType.AssetGroup;

    public Step4ViewModel(SharedState state)
    {
        _state = state;
        LuaImagePrefabId = LocalProfile.Current.LuaImagePrefabId;
        LuaCircleAssetId = LocalProfile.Current.LuaCircleAssetId;
        LuaPackMode = string.IsNullOrWhiteSpace(LocalProfile.Current.LuaPackMode)
            ? "inline" : LocalProfile.Current.LuaPackMode;
    }

    public async void OnEnterStep()
    {
        ObjectName = _state.ProjectName;
        ObjectIdStart = _state.ProjectType == GiaProjectType.UiControl ? 1073741843m : 1073741893m;
        ObjectTypeIndex = _state.ProjectType == GiaProjectType.UiControl ? 0 : 1;
        IsUiControl = ObjectTypeIndex == 0;
        IsAssetGroup = ObjectTypeIndex == 1;
        double sf = _state.Engine.Settings.ScaleFactor > 0 ? _state.Engine.Settings.ScaleFactor : 1.0;
        ScaleFactor = sf;   // 触发引擎更新与预览
        ScalePercent = Math.Clamp(sf * 100, 10, 500);   // 同步滑块显示（无循环：OnScaleFactorChanged 不回写 ScalePercent）
        UpdateMapping();
        UpdatePreview();
        OnPropertyChanged(nameof(PackHint));
                OnPropertyChanged(nameof(PackAdvice));
                OnPropertyChanged(nameof(PackAdviceLevel));
                OnPropertyChanged(nameof(PackBarCompressedPx));
                OnPropertyChanged(nameof(PackBarDecoderPx));
                OnPropertyChanged(nameof(PackBarSavedPx));
                OnPropertyChanged(nameof(PackBarOverflowPx));
                OnPropertyChanged(nameof(PackBarLegend));   // 图元数在步骤 3 变了，这里要重算预估
        await SyncIndexAsync();
    }

    partial void OnIsUiControlChanged(bool value)
    {
        ObjectTypeIndex = value ? 0 : 1;
    }

    partial void OnIsAssetGroupChanged(bool value)
    {
        ObjectTypeIndex = value ? 1 : 0;
    }

    partial void OnScalePercentChanged(double value)
    {
        ScaleFactor = Math.Round(value / 100.0, 3);
    }

    public string ScalePercentText => $"{ScalePercent:F0}%（{ScaleFactor:F2}x）";

    partial void OnScaleFactorChanged(double value)
    {
        // 实时更新引擎缩放并重渲染预览
        _state.Engine.Settings.ScaleFactor = value;
        if (_state.Engine.AppliedShapes.Count > 0)
            UpdatePreview();
        UpdateMapping();
        OnPropertyChanged(nameof(ScalePercentText));
    }

    /// <summary>从服务器同步当前账户的索引值</summary>
    [RelayCommand]
    private async Task SyncIndexAsync()
    {
        if (!_state.Api.IsAvailable)
        {
            IndexSyncText = "离线版没有索引服务";
            return;
        }

        IndexSyncText = "正在同步...";
        try
        {
            var result = await _state.Api.GetNextObjectIdAsync();
            if (result != null && result.ObjectIdStart > 0)
            {
                ObjectIdStart = result.ObjectIdStart;
                IndexSyncText = "索引值已同步";   // 左侧绿色勾图标已表示状态，文本不再重复
                long created = (long)result.ObjectIdStart - BaseObjectId;
                IndexCreatedText = $"已创建 {Math.Max(0, created)} 个索引";
            }
            else
            {
                IndexSyncText = "同步失败，点击重试";
            }
        }
        catch
        {
            IndexSyncText = "同步失败，点击重试";
        }
    }

    private void UpdateMapping()
    {
        var engine = _state.Engine;
        double matchPct = engine.InitialError > 0
            ? (1 - engine.TotalError / engine.InitialError) * 100 : 0;
        InfoText = $"拟合结果: {engine.ShapeCount} 个形状 | 匹配度: {matchPct:F1}%";

        var mapping = engine.ComputeMapping();
        MappingText = $"缩放 {mapping.scale:F3}x | 偏移 ({mapping.offX:F1}, {mapping.offY:F1})";
        MappingDetail = $"源图 {engine.ImageWidth}×{engine.ImageHeight} → GIA画布 1600×900\n安全框 1120×630 | 中心 (800,450) | Y轴翻转";
    }

    private void UpdatePreview()
    {
        var preview = _state.Engine.RenderShapesOnly();
        if (preview != null)
        {
            PreviewSource = Converters.BitmapToSourceConverter.ToBitmapSource(preview);
            _state.ResultImage?.Dispose();
            _state.ResultImage = preview;
        }
    }

    [RelayCommand]
    private async Task ExportGia()
    {
        if (_state.Engine.AppliedShapes.Count == 0)
        {
            FluentDialog.Show("没有可导出的形状", "提示",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // 组内对象上限 500：超过时警示弹窗并阻止导出
        if (GroupPackSize > 500)
        {
            new GroupLimitDialog { Owner = System.Windows.Application.Current?.MainWindow }.ShowDialog();
            return;
        }

        if (!_state.Api.IsAvailable)
        {
            // 社区版（离线）：生成 GIA 是云端专有的一步，不能在本地补出来。
            // 与其让人点了没反应，不如把"为什么不行 / 还能做什么"说清楚。
            FluentDialog.Show(
                "这个版本不会联网，因此不能生成 .gia 文件。\n\n" +
                "为什么：GIA 打包是服务端的专有环节，客户端里没有这段逻辑。\n" +
                "还能做什么：拟合结果可以通过命令台导出为 Lua 脚本 / 数据集（export 系列命令）；\n" +
                "如果想要 .gia，需要把官方云端补丁（GE_IMG_Tool.Cloud.dll）放到 exe 同目录后重启。",
                "离线版不支持生成 GIA", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!_state.Api.IsRegistered)
        {
            FluentDialog.Show(
                "设备未注册，请先在「设置」中完成注册。",
                "无法导出", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        IsTaskRunning = true;
        TaskStatus = "正在连接云端…";
        TaskDetail = "获取对象索引中";

        try
        {
            // 1. 获取对象索引
            var objIdResult = await _state.Api.GetNextObjectIdAsync();
            uint idStart = objIdResult?.ObjectIdStart ?? (uint)ObjectIdStart;

            TaskStatus = "正在生成 GIA 文件...";
            TaskDetail = $"对象索引: 0x{idStart:X8}";

            // 2. 生成JSON并调用服务器API
            var json = _state.Engine.ExportToJson(ProjectType, ObjectName, idStart, GroupPackSize, _state.Api.Uid);
            var result = await _state.Api.GenerateGiaAsync(json);

            if (result.Success && result.GiaDataBase64 != null)
            {
                TaskStatus = "正在准备文件...";
                TaskProgress = 100;

                // 3. 解码 GIA 数据到内存
                var giaBytes = Convert.FromBase64String(result.GiaDataBase64);

                // 4. 弹出保存对话框（此时文件已在内存中准备就绪）
                HideTaskStatus();

                var sfd = new Microsoft.Win32.SaveFileDialog
                {
                    Filter = "GIA 文件|*.gia|所有文件|*.*",
                    Title = "导出 GIA 文件",
                    FileName = $"{ObjectName}.gia",
                };
                if (sfd.ShowDialog() != true) return;

                // 5. 写入文件
                await File.WriteAllBytesAsync(sfd.FileName, giaBytes);

                var m = _state.Engine.ComputeMapping();
                string idInfo = result.ObjectIdStart > 0 ? $"\n对象索引: 0x{result.ObjectIdStart:X8}" : "";

                IsExported = true;

                // 6. 弹出导出完成窗口
                var completionDlg = new ExportCompleteWindow(
                    sfd.FileName,
                    result.GiaSize,
                    _state.Engine.ShapeCount,
                    m.scale,
                    m.offX,
                    m.offY,
                    result.ObjectIdStart,
                    result.QuotaRemaining,
                    result.QuotaTotal,
                    idInfo);
                completionDlg.ShowDialog();
            }
            else if (result.Error == "QUOTA_EXCEEDED")
            {
                string resetInfo = result.NextResetTime ?? (_state.Api.QuotaResetInHours > 0 ? $"{_state.Api.QuotaResetInHours:F1} 小时后" : "稍后");
                HideTaskStatus();
                FluentDialog.Show(
                    $"请求额度已用完\n\n额度将在 {resetInfo} 刷新\n或联系管理员增加额度",
                    "额度不足", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            else if (result.Error == "USER_NOT_FOUND")
            {
                HideTaskStatus();
                FluentDialog.Show("用户不存在，请联系管理员。", "导出失败", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            else if (result.Error == "USER_BANNED")
            {
                HideTaskStatus();
                FluentDialog.Show("您的账号已被禁用，无法导出。请联系管理员。", "导出失败", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            else if (result.Error == "DEVICE_NOT_REGISTERED")
            {
                HideTaskStatus();
                FluentDialog.Show("设备未注册，需要重新注册才能导出。", "导出失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            else if (result.Error == "INVALID_GIA_FILE")
            {
                HideTaskStatus();
                FluentDialog.Show("生成的 GIA 数据无效，请检查项目设置后重试。", "导出失败", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            else
            {
                HideTaskStatus();
                FluentDialog.Show($"导出失败: {ApiErrorMessages.GetMessageWithCode(result.Error, result.Message)}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        catch (Exception ex)
        {
            HideTaskStatus();
            FluentDialog.Show($"导出失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>
    /// 导出数据集：图元 + 重建参数 + 可直接挂进千星沙箱的 Lua。
    /// </summary>
    /// <remarks>
    /// 与「导出为 GIA 对象组」最大的区别是**它不需要联网**，也不需要注册——
    /// 产物全是本地文件（JSON / CSV / PNG / Lua）。
    /// </remarks>
    /// <summary>
    /// 「进行输出设置」：开三步向导（选类型 → 各自设置），收回结果后走对应的导出。
    /// 导出页本身只留缩放滑块和这一个按钮，其余全收进弹窗。
    /// </summary>
    [RelayCommand]
    private async Task OpenExportWizard()
    {
        if (_state.Engine.AppliedShapes.Count == 0)
        {
            FluentDialog.Show("还没有拟合结果，先回到上一步拟一次。", "提示",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var dlg = new ExportWizardDialog(
            _state.Engine.AppliedShapes.Count,
            _state.Api.IsAvailable,
            _luaFileName, LuaImagePrefabId, FixedCircleAssetId, LuaPackMode, _exportFullDataset,
            _preciseGeometry, LuaProjection.CreateEntries(_state.Engine))
        {
            Owner = System.Windows.Application.Current?.MainWindow,
        };
        if (dlg.ShowDialog() != true) return;

        var r = dlg.Result;
        if (r.Kind == ExportKind.Gia)
        {
            ObjectName = r.ObjectName;
            ObjectTypeIndex = r.IsAssetGroup ? 1 : 0;
            IsUiControl = !r.IsAssetGroup;
            IsAssetGroup = r.IsAssetGroup;
            await ExportGia();
        }
        else if (r.Kind == ExportKind.Lua)
        {
            _luaFileName = r.FileName;
            LuaImagePrefabId = r.PrefabId;
            LuaCircleAssetId = FixedCircleAssetId;
            LuaPackMode = r.PackMode;
            _exportFullDataset = r.FullDataset;
            _preciseGeometry = r.PreciseGeometry;
            ExportDataset();
        }
    }

    [RelayCommand]
    private void ExportDataset()
    {
        var engine = _state.Engine;
        if (engine.AppliedShapes.Count == 0)
        {
            FluentDialog.Show("没有可导出的图元，请先拟合", "提示",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var folder = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择数据集输出目录（会在里面生成 JSON / CSV / PNG 与 lua 子目录）",
            Multiselect = false,
        };
        if (folder.ShowDialog() != true) return;

        try
        {
            var options = new DatasetExportOptions
            {
                OutDir = folder.FolderName,
                SourceFileName = engine.SourcePath ?? "source.png",
                SourceWidth = engine.SourceOriginalWidth,
                SourceHeight = engine.SourceOriginalHeight,
                OriginalWidth = engine.OriginalWidth,
                OriginalHeight = engine.OriginalHeight,
                HasAlpha = _state.SourceImage?.PixelFormat is System.Drawing.Imaging.PixelFormat.Format32bppArgb
                           or System.Drawing.Imaging.PixelFormat.Format32bppPArgb,
                ProjectName = _state.ProjectName,
                Lua = new DatasetLuaBinding
                {
                    ContainerName = LocalProfile.Current.LuaContainerName,
                    ImagePrefabId = LuaImagePrefabId,
                    CircleAssetId = FixedCircleAssetId,
                    Pack = LuaPackWriter.ParseMode(LuaPackMode),
                    PreciseGeometry = _preciseGeometry,
                    LuaFileName = _luaFileName,
                    ExportFullDataset = _exportFullDataset,
                },
            };

            var result = DatasetExporter.Export(engine, options);

            // 记下绑定参数，下次不用重填
            LocalProfile.Current.LuaImagePrefabId = LuaImagePrefabId;
            LocalProfile.Current.LuaCircleAssetId = LuaCircleAssetId;
            LocalProfile.Current.LuaPackMode = LuaPackWriter.ModeName(options.Lua.Pack);
            LocalProfile.Save();
            IsExported = true;

            var packLine = result.PackMode == PackMode.Off
                ? $"数据格式：明文紧凑行（{result.LegacyChars} 字符）"
                : $"数据格式：GPSS {LuaPackWriter.ModeName(result.PackMode)}"
                  + $"（数据 {result.PackChars} 字符，明文 {result.LegacyChars} 字符，{result.PackRatio:F2}x；"
                  + $"脚本共 {result.ScriptChars} 字符）";

            if (result.VisualScore is double before && result.LuaVisualScore is double after)
                packLine += $"\n感知分  图元 {before:F2}  ·  Lua 参数重绘 {after:F2}";
            var warn = result.Warnings.Count > 0
                ? "\n\n注意：\n· " + string.Join("\n· ", result.Warnings)
                : "";
            var ask = FluentDialog.Show(
                $"数据集已导出到：\n{result.OutDir}\n\n"
                + $"图元 {result.ShapeCount} 个 · 覆盖率 {result.CoveragePercent:F1}% · 改善 {result.MatchPercent:F1}%\n"
                + packLine + "\n"
                + $"共 {result.Files.Count} 个文件（含 lua 子目录）{warn}\n\n"
                + "要不要打开输出目录？",
                "导出数据集完成", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (ask == MessageBoxResult.Yes)
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(result.OutDir)
                {
                    UseShellExecute = true,
                });
        }
        catch (Exception ex)
        {
            FluentDialog.Show($"导出数据集失败：{ex.Message}", "导出失败",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private void ExportImage()
    {
        var img = _state.Engine.GetPreviewImage();
        if (img == null)
        {
            FluentDialog.Show("没有可导出的图片", "提示",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var sfd = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "PNG 图片|*.png|JPEG 图片|*.jpg|BMP 图片|*.bmp",
            Title = "导出图片",
            FileName = $"{ObjectName}.png",
        };
        if (sfd.ShowDialog() != true) return;

        try
        {
            var fmt = System.Drawing.Imaging.ImageFormat.Png;
            string ext = System.IO.Path.GetExtension(sfd.FileName).ToLowerInvariant();
            if (ext == ".jpg" || ext == ".jpeg") fmt = System.Drawing.Imaging.ImageFormat.Jpeg;
            else if (ext == ".bmp") fmt = System.Drawing.Imaging.ImageFormat.Bmp;
            img.Save(sfd.FileName, fmt);
            FluentDialog.Show($"已导出到:\n{sfd.FileName}", "导出成功",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            FluentDialog.Show($"导出失败: {ex.Message}", "错误",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    public void ShowTaskStatus(string status, string? detail = null, int progress = -1)
    {
        IsTaskRunning = true;
        TaskStatus = status;
        TaskDetail = detail ?? string.Empty;
        TaskProgress = progress >= 0 ? Math.Clamp(progress, 0, 100) : 0;
    }

    public void HideTaskStatus()
    {
        IsTaskRunning = false;
        TaskStatus = string.Empty;
        TaskDetail = string.Empty;
        TaskProgress = 0;
    }
}
