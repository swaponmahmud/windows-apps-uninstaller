using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace WindowsAppsUninstaller.Services;

public sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError)
{
    public bool Succeeded => ExitCode == 0;
    public bool AlreadyAbsent { get; init; }
}

public static class ProcessRunner
{
    public static async Task<ProcessResult> RunAsync(
        string fileName,
        string arguments,
        bool elevate = false,
        CancellationToken cancellationToken = default)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = elevate,
            Verb = elevate ? "runas" : string.Empty,
            CreateNoWindow = !elevate,
            WindowStyle = elevate ? ProcessWindowStyle.Normal : ProcessWindowStyle.Hidden,
            RedirectStandardOutput = !elevate,
            RedirectStandardError = !elevate,
            StandardOutputEncoding = elevate ? null : Encoding.UTF8,
            StandardErrorEncoding = elevate ? null : Encoding.UTF8
        };

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
                return new ProcessResult(-1, string.Empty, "The process could not be started.");

            if (elevate)
            {
                await process.WaitForExitAsync(cancellationToken);
                return new ProcessResult(process.ExitCode, string.Empty, string.Empty);
            }

            var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
            return new ProcessResult(process.ExitCode, await stdoutTask, await stderrTask);
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return new ProcessResult(1223, string.Empty, "Administrator approval was cancelled.");
        }
        catch (Exception ex)
        {
            return new ProcessResult(-1, string.Empty, ex.Message);
        }
    }

    public static string EncodePowerShell(string script) =>
        Convert.ToBase64String(Encoding.Unicode.GetBytes(script));

    public static async Task<ProcessResult> RunPowerShellAsync(
        string script,
        bool elevate = false,
        CancellationToken cancellationToken = default)
    {
        var encoded = EncodePowerShell(script);
        var result = await RunAsync("powershell.exe", $"-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}", elevate, cancellationToken);
        return result with { StandardError = DecodePowerShellError(result.StandardError) };
    }

    internal static string DecodePowerShellError(string stderr)
    {
        if (!stderr.Contains("#< CLIXML", StringComparison.Ordinal)) return stderr;
        var plain = stderr.Replace("#< CLIXML", "", StringComparison.Ordinal);
        plain = Regex.Replace(plain, @"<Objs(?=[\s>]).*?</Objs>", match =>
        {
            try
            {
                var xml = XDocument.Parse(match.Value);
                var errors = xml.Descendants()
                    .Where(node => node.Name.LocalName == "S" && (string?)node.Attribute("S") == "Error")
                    .Select(node => XmlConvert.DecodeName(node.Value));
                return string.Concat(errors);
            }
            catch (XmlException) { return ""; }
        }, RegexOptions.Singleline);
        var incomplete = plain.IndexOf("<Objs", StringComparison.Ordinal);
        return (incomplete >= 0 ? plain[..incomplete] : plain).Trim();
    }
}
