using System.Text.RegularExpressions;
using WindowsAppsUninstaller.Models;

namespace WindowsAppsUninstaller.Services;

public sealed record UninstallOutcome(InstalledApp App, ProcessResult Result)
{
    public bool RequiresRestart => App.Kind == AppKind.Desktop && Result.ExitCode is 1641 or 3010;
    public bool Succeeded => Result.Succeeded || RequiresRestart;
    public string Error => string.IsNullOrWhiteSpace(Result.StandardError)
        ? $"The uninstaller returned exit code {Result.ExitCode}." : Result.StandardError.Trim();
}

public sealed class UninstallService
{
    private static readonly Regex ProductCodeRegex = new(@"\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}", RegexOptions.Compiled);

    public Task<ProcessResult> UninstallAsync(InstalledApp app, bool allUsers, CancellationToken cancellationToken = default) =>
        !app.CanUninstallInScope(allUsers)
            ? Task.FromResult(new ProcessResult(-1, "", "This app is protected or requires all-users scope."))
            : app.Kind == AppKind.Store
            ? AppxRemovalService.RemoveAsync(app, allUsers, cancellationToken)
            : UninstallDesktopAppAsync(app, cancellationToken);

    public Task<IReadOnlyList<UninstallOutcome>> UninstallBatchAsync(
        IReadOnlyList<InstalledApp> apps, bool allUsers, Action<int, InstalledApp> starting) =>
        RunBatchAsync(apps, allUsers, starting, (app, useAllUsers) => UninstallAsync(app, useAllUsers));

    internal static async Task<IReadOnlyList<UninstallOutcome>> RunBatchAsync(
        IReadOnlyList<InstalledApp> apps, bool allUsers, Action<int, InstalledApp> starting,
        Func<InstalledApp, bool, Task<ProcessResult>> uninstall)
    {
        var outcomes = new List<UninstallOutcome>(apps.Count);
        for (var index = 0; index < apps.Count; index++)
        {
            var app = apps[index];
            starting(index + 1, app);
            ProcessResult result;
            try
            {
                result = app.CanUninstallInScope(allUsers)
                    ? await uninstall(app, allUsers && app.Kind == AppKind.Store)
                    : new ProcessResult(-1, "", "This app is protected or requires all-users scope.");
            }
            catch (Exception ex) { result = new ProcessResult(-1, "", ex.Message); }
            outcomes.Add(new UninstallOutcome(app, result));
        }
        return outcomes;
    }

    private static Task<ProcessResult> UninstallDesktopAppAsync(InstalledApp app, CancellationToken cancellationToken)
    {
        var command = !string.IsNullOrWhiteSpace(app.UninstallCommand)
            ? app.UninstallCommand.Trim()
            : app.QuietUninstallCommand.Trim();

        if (string.IsNullOrWhiteSpace(command))
            return Task.FromResult(new ProcessResult(-1, string.Empty, "No uninstall command is registered for this application."));

        var productCode = ProductCodeRegex.Match(command);
        if (productCode.Success && command.Contains("msiexec", StringComparison.OrdinalIgnoreCase))
            return ProcessRunner.RunAsync("msiexec.exe", $"/x {productCode.Value} REBOOT=ReallySuppress", cancellationToken: cancellationToken);

        // The command is read from Windows' registered uninstall entry. cmd.exe preserves vendor-specific quoting.
        return ProcessRunner.RunAsync("cmd.exe", $"/d /s /c \"{command}\"", cancellationToken: cancellationToken);
    }
}
