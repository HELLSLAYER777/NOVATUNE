using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text;
namespace NovaTune;

// Starts NovaTune at sign-in through a Windows scheduled task, with administrator rights and no UAC prompt.
public static class Autostart
{
    const string TaskName = "NovaTune";

    static (int Code, string Output) Run(string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("schtasks.exe", args)
            { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true })!;
            var o = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit();
            return (p.ExitCode, o);
        }
        catch (Exception ex) { return (-1, ex.Message); }
    }

    public static bool IsEnabled() => Run($"/Query /TN {TaskName}").Code == 0;

    // Returns null on success, otherwise the error text.
    public static string? Set(bool on)
    {
        if (!on) { var d = Run($"/Delete /TN {TaskName} /F"); return d.Code == 0 ? null : d.Output.Trim(); }
        string esc(string s) => System.Security.SecurityElement.Escape(s) ?? s;
        var exe = Environment.ProcessPath ?? "";
        var user = WindowsIdentity.GetCurrent().Name;
        var xml = $"""
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>{esc(user)}</UserId></LogonTrigger></Triggers>
  <Principals><Principal id="Author"><UserId>{esc(user)}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
  <Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><ExecutionTimeLimit>PT0S</ExecutionTimeLimit><Enabled>true</Enabled></Settings>
  <Actions Context="Author"><Exec><Command>{esc(exe)}</Command><Arguments>--minimized</Arguments></Exec></Actions>
</Task>
""";
        var path = Path.Combine(Path.GetTempPath(), "novatune-task.xml");
        try
        {
            File.WriteAllText(path, xml, Encoding.Unicode);
            var r = Run($"/Create /TN {TaskName} /XML \"{path}\" /F");
            return r.Code == 0 ? null : r.Output.Trim();
        }
        finally { try { File.Delete(path); } catch { } }
    }
}
