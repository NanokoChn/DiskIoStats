using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using DiskIoStats.Helpers;

namespace DiskIoStats.Support;

/// <summary>将更新脚本与计划写入 staging 并以隐藏 PowerShell 进程启动。</summary>
internal static class UpdateInstaller
{
    public const string ScriptFileName = "update-apply.ps1";
    public const string PlanFileName = "plan.json";

    public static bool PrepareAndLaunch(UpdateApplyPlan plan)
    {
        try
        {
            Directory.CreateDirectory(plan.StagingDir);
            var scriptPath = Path.Combine(plan.StagingDir, ScriptFileName);
            var planPath = Path.Combine(plan.StagingDir, PlanFileName);

            File.WriteAllText(scriptPath, UpdateApplyScriptBuilder.BuildScriptContent(), new UTF8Encoding(false));
            var planJson = JsonSerializer.Serialize(plan, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(planPath, planJson, new UTF8Encoding(false));

            var powershellPath = ResolvePowerShellPath();
            var startInfo = new ProcessStartInfo
            {
                FileName = powershellPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-NonInteractive");
            startInfo.ArgumentList.Add("-ExecutionPolicy");
            startInfo.ArgumentList.Add("Bypass");
            startInfo.ArgumentList.Add("-WindowStyle");
            startInfo.ArgumentList.Add("Hidden");
            startInfo.ArgumentList.Add("-File");
            startInfo.ArgumentList.Add(scriptPath);
            startInfo.ArgumentList.Add("-PlanPath");
            startInfo.ArgumentList.Add(planPath);

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                ErrorLogger.Log(
                    new InvalidOperationException("Process.Start returned null."),
                    "UpdateInstaller.PrepareAndLaunch");
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            ErrorLogger.Log(ex, "UpdateInstaller.PrepareAndLaunch");
            return false;
        }
    }

    internal static string ResolvePowerShellPath()
    {
        var systemDirectory = Environment.GetFolderPath(Environment.SpecialFolder.System);
        if (!string.IsNullOrWhiteSpace(systemDirectory))
        {
            var candidate = Path.Combine(systemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return "powershell.exe";
    }
}