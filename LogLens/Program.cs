using LogLens.Services;

namespace LogLens;

/// <summary>
/// The entry point, ahead of WPF's. Started with <c>--mcp</c>, LogLens is a Model
/// Context Protocol server on standard input and output for Copilot or Claude to
/// read the issue database through (see <see cref="McpServer"/>); nothing of WPF is
/// touched on that path. Otherwise this hands straight to the generated
/// <c>App.Main</c>, splash screen and all.
///
/// The exe is a GUI-subsystem program, so it has no console of its own - but a
/// client that starts it with redirected pipes still gets working standard handles,
/// which is the only way an MCP client ever starts a server.
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (McpServer.IsRequested(args)) return McpServer.RunStdio(args);

        App.Main();
        return 0;
    }
}
