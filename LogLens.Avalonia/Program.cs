using Avalonia;

namespace LogLens.Avalonia;

internal static class Program
{
    /// <summary>
    /// Started with <c>--mcp</c> this is LogLens's MCP server on standard input and
    /// output, for Copilot or Claude to read the issue database through, and no
    /// window is created. Same switch and same Core class as the Windows app.
    /// </summary>
    [STAThread]
    public static int Main(string[] args)
    {
        if (LogLens.Services.McpServer.IsRequested(args))
            return LogLens.Services.McpServer.RunStdio(args);

        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
