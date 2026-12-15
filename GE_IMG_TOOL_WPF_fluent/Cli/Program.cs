namespace GE_IMG_Tool.Cli;

/// <summary>
/// 进程入口。同一个 exe 两种模式：
/// <list type="bullet">
/// <item>不带参数 → 图形界面，与加命令台之前逐字等价；</item>
/// <item>带参数 → 后台命令台，<b>完全不构造 WPF Application</b>（不解析 App.xaml、不加载资源字典）。</item>
/// </list>
/// <para>
/// 之所以在创建 <see cref="App"/> 之前分流，而不是在 <c>App.OnStartup</c> 里判断：
/// agent 对一张图要调用几十次命令，若走 OnStartup 分流，每次都要白付一遍
/// App.xaml + 全套主题资源字典的解析开销。
/// </para>
/// </summary>
internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (CliRunner.IsCliInvocation(args))
        {
            // 命令台也要能用到云端补丁：comment.* / kb.* 走的就是补丁提供的评论网关。
            // 放在这里而不是 CliRunner 里，是为了让它对两种模式都只执行一次。
            CloudPluginHost.LoadOnce();
            return CliRunner.Run(args);
        }

        // GUI 分支：等价于 WPF SDK 在 obj/.../App.g.cs 里生成的 Main。
        // App.xaml 的 StartupUri 保留着，InitializeComponent() 会据此设好启动窗口。
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
