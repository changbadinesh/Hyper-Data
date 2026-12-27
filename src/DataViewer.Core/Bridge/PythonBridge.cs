using System.Diagnostics;
using System.Text.Json;

namespace DataViewer.Core.Bridge;

/// <summary>
/// Optional out-of-process Python bridge for C-extension formats (h5py, faiss, hnswlib, annoy, lance, torch).
/// Never blocks the UI; gracefully reports when an optional Python package is not installed.
/// </summary>
public static class PythonBridge
{
    public static async Task<(bool Success, string StdOut, string StdErr)> RunScriptAsync(
        string pythonCode,
        IEnumerable<string> args,
        CancellationToken ct = default)
    {
        string tmpScript = Path.Combine(Path.GetTempPath(), $"hdv_bridge_{Guid.NewGuid():N}.py");
        await File.WriteAllTextAsync(tmpScript, pythonCode, ct);
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "python",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add(tmpScript);
            foreach (var a in args)
                psi.ArgumentList.Add(a);

            using var proc = Process.Start(psi);
            if (proc is null)
                return (false, "", "Failed to start python.exe");

            var outTask = proc.StandardOutput.ReadToEndAsync(ct);
            var errTask = proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);

            return (proc.ExitCode == 0, await outTask, await errTask);
        }
        catch (Exception ex)
        {
            return (false, "", ex.Message);
        }
        finally
        {
            try { File.Delete(tmpScript); } catch { }
        }
    }

    public static async Task<JsonDocument?> RunJsonAsync(string pythonCode, IEnumerable<string> args, CancellationToken ct = default)
    {
        var (ok, stdout, _) = await RunScriptAsync(pythonCode, args, ct);
        if (!ok || string.IsNullOrWhiteSpace(stdout)) return null;
        try { return JsonDocument.Parse(stdout); }
        catch { return null; }
    }
}
