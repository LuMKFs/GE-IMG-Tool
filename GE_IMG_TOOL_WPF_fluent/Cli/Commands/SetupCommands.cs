namespace GE_IMG_Tool.Cli;

/// <summary>步骤 1（对象模式设置）的命令，对应 Step1View 上的两个输入项。</summary>
internal static class SetupCommands
{
    public static object? SetProjectName(CliContext c)
    {
        var name = c.RequireArg(0, "项目名称");
        c.EnsureNoExtraArgs(1);

        if (string.IsNullOrWhiteSpace(name))
            throw CliFailureException.Usage("项目名称不能为空");

        c.Session.ProjectName = name.Trim();

        return new Dictionary<string, object?>
        {
            ["project_name"] = c.Session.ProjectName,
        };
    }

    public static object? SetObjectType(CliContext c)
    {
        var text = c.RequireArg(0, "对象类型");
        c.EnsureNoExtraArgs(1);

        if (!ProjectTypeNames.TryParse(text, out var type))
            throw CliFailureException.Usage($"无法识别的对象类型: {text}",
                "可选: ui_control（界面控件组）| asset_group（素材组）");

        c.Session.ProjectType = ProjectTypeNames.ToCli(type);

        return new Dictionary<string, object?>
        {
            ["object_type"] = c.Session.ProjectType,
            ["description"] = ProjectTypeNames.Describe(type),
        };
    }

    public static object? Show(CliContext c)
    {
        c.EnsureNoExtraArgs();

        ProjectTypeNames.TryParse(c.Session.ProjectType, out var type);

        return new Dictionary<string, object?>
        {
            ["project_name"] = c.Session.ProjectName,
            ["object_type"] = c.Session.ProjectType,
            ["description"] = ProjectTypeNames.Describe(type),
        };
    }
}
