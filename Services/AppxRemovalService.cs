using System.Text;
using System.Text.Json;
using WindowsAppsUninstaller.Models;

namespace WindowsAppsUninstaller.Services;

public sealed record AppxRegistration(string Package, string UserSid, bool IsBundle);
public sealed record AppxRemovalPlan(AppxRegistration[] Registrations, string[] Provisioned)
{
    public bool HasTargets => Registrations.Length > 0 || Provisioned.Length > 0;
}

internal static class AppxRemovalService
{
    internal const string UserSidScript = """
        function Get-PackageUserSid($identity) {
            # Windows PowerShell returns an AppxUserSecurityId struct with a Sid field.
            $sid = if ($identity -is [string]) { $identity }
                elseif ($identity -is [Security.Principal.SecurityIdentifier]) { $identity.Value }
                else { $identity.Sid }
            if ($sid -is [string] -and $sid -match '\AS-\d+(?:-\d+)+\z') { $sid }
        }
        """;

    private static readonly Lazy<string> Script = new(() =>
    {
        using var stream = typeof(AppxRemovalService).Assembly.GetManifestResourceStream("WindowsAppsUninstaller.AppxRemoval.ps1")
            ?? throw new InvalidOperationException("The Windows package removal script is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    public static async Task<AppxRemovalPlan> PreviewAsync(InstalledApp app, bool allUsers)
    {
        var result = await RunAsync(app, allUsers, "Preview");
        if (!result.Succeeded) throw new InvalidOperationException(result.StandardError);
        return JsonSerializer.Deserialize<AppxRemovalPlan>(result.StandardOutput.Trim())
            ?? throw new InvalidOperationException("Windows returned an invalid removal plan.");
    }

    public static Task<ProcessResult> RemoveAsync(InstalledApp app, bool allUsers, CancellationToken cancellationToken) =>
        RunAsync(app, allUsers, "Normal", cancellationToken: cancellationToken);

    public static Task<ProcessResult> ForceAsync(InstalledApp app, bool allUsers, AppxRemovalPlan plan) =>
        RunAsync(app, allUsers, "Force", plan);

    private static async Task<ProcessResult> RunAsync(InstalledApp app, bool allUsers, string mode,
        AppxRemovalPlan? expected = null, CancellationToken cancellationToken = default)
    {
        if (!app.CanUninstall || app.Kind != AppKind.Store ||
            string.IsNullOrWhiteSpace(app.PackageName) || string.IsNullOrWhiteSpace(app.PackageFamilyName))
            return new ProcessResult(-1, "", "Windows did not provide an eligible package identity.");

        var result = await ProcessRunner.RunPowerShellAsync(BuildScript(app, allUsers, mode, expected), cancellationToken: cancellationToken);
        if (result.Succeeded)
            return result with { AlreadyAbsent = result.StandardOutput.Trim() == "AlreadyAbsent" };
        var error = string.IsNullOrWhiteSpace(result.StandardError)
            ? $"Windows package removal returned exit code {result.ExitCode}." : result.StandardError.Trim();
        if (error.Contains("0x80070002", StringComparison.OrdinalIgnoreCase))
            error += "\n\nWindows could not find a file, path, or registration needed for this package. See the AppXDeployment-Server event log for the missing item.";
        return result with { StandardError = error };
    }

    internal static string BuildScript(InstalledApp app, bool allUsers, string mode, AppxRemovalPlan? expected = null)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Name = app.PackageName,
            Family = app.PackageFamilyName,
            AllUsers = allUsers,
            Mode = mode,
            Expected = expected
        });
        return "$ProgressPreference = 'SilentlyContinue'\n"
            + UserSidScript + "\n"
            + $"$request = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{Convert.ToBase64String(data)}')) | ConvertFrom-Json\n"
            + Script.Value;
    }
}
