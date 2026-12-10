using ProjectBunny.Core.Services;

namespace ProjectBunny.App;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length == 3 && args[0] == "--worker")
        {
            return ElevationService.RunWorkerEntrypoint(args[1], args[2]);
        }

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
