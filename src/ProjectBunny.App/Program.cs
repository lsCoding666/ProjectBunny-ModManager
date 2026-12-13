using ProjectBunny.Core.Services;

namespace ProjectBunny.App;

public sealed record AppLaunchOptions(
    string? ProfileName,
    bool ResetProfile,
    bool IsolatedSkills,
    bool PostUpgrade = false);

public static class Program
{
    public static AppLaunchOptions LaunchOptions { get; private set; } = new(null, false, false, false);

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length == 3 && args[0] == "--worker")
        {
            return ElevationService.RunWorkerEntrypoint(args[1], args[2]);
        }

        string? profileName = null;
        var resetProfile = false;
        var isolatedSkills = false;
        var postUpgrade = false;

        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].Equals("--profile", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                profileName = args[++i];
            }
            else if (args[i].StartsWith("--profile=", StringComparison.OrdinalIgnoreCase))
            {
                profileName = args[i]["--profile=".Length..];
            }
            else if (args[i].Equals("--reset-profile", StringComparison.OrdinalIgnoreCase))
            {
                resetProfile = true;
            }
            else if (args[i].Equals("--isolated-skills", StringComparison.OrdinalIgnoreCase))
            {
                isolatedSkills = true;
            }
            else if (args[i].Equals("--post-upgrade", StringComparison.OrdinalIgnoreCase))
            {
                postUpgrade = true;
            }
        }

        LaunchOptions = new AppLaunchOptions(profileName, resetProfile, isolatedSkills, postUpgrade);

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
