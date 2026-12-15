using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace GE_IMG_Tool.ViewModels;

public partial class Step1ViewModel : ObservableObject
{
    private readonly SharedState _state;

    [ObservableProperty]
    private GiaProjectType _projectType;

    [ObservableProperty]
    private string _projectName = string.Empty;

    public Step1ViewModel(SharedState state)
    {
        _state = state;
        RefreshFromState();
    }

    public void RefreshFromState()
    {
        ProjectType = _state.ProjectType;
        ProjectName = _state.ProjectName;
    }

    /// <summary>UI Control 模式描述</summary>
    public string UiControlDescription =>
        "以对象为中心的界面元素，Level=21，适合创建交互式界面组件";

    /// <summary>Asset Group 模式描述</summary>
    public string AssetGroupDescription =>
        "以素材组合为中心的设计元素，Level=61，适合创建可组合的图形素材";

    partial void OnProjectTypeChanged(GiaProjectType value)
    {
        // 实时同步给 SharedState（即使未点击"下一步"也能预览）
        _state.ProjectType = value;
    }

    partial void OnProjectNameChanged(string value)
    {
        if (!string.IsNullOrEmpty(value))
            _state.ProjectName = value;
    }
}
