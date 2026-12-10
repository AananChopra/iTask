using iTask.Utilities;

namespace iTask;

public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // Before anything of WPF loads: the guard is a tiny process that only waits.
        if (args.Length >= 2 && args[0] == CrashGuard.Arg)
        {
            CrashGuard.Run(args[1]);
            return;
        }
        var app = new App();
        app.InitializeComponent();
        app.Run();
    }
}
