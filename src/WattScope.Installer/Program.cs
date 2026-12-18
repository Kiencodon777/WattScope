using System.Windows;

namespace WattScope.Installer;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var options = InstallOptions.ParseArgs(args);

        if (options.Unattended)
        {
            var engine = new InstallEngine();
            var progress = new Progress<(int Percent, string Message)>(p =>
            {
                Console.WriteLine($"[{p.Percent,3}%] {p.Message}");
            });

            var (ok, summary) = options.Action == InstallerAction.Install
                ? engine.InstallAsync(options, progress).GetAwaiter().GetResult()
                : engine.UninstallAsync(options, progress).GetAwaiter().GetResult();

            Console.WriteLine(summary);
            return ok ? 0 : 1;
        }

        var app = new Application();
        var window = new InstallerWindow(options);
        app.Run(window);
        return 0;
    }
}
