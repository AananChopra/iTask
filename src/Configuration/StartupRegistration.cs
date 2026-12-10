using iTask.Utilities;
using Microsoft.Win32;

namespace iTask.Configuration;

/// <summary>
/// "Start with Windows", through a Task Scheduler task that runs at sign-in. Explorer holds back
/// everything in the Run key until the desktop has settled (measured: about 45 s); a task isn't.
/// A standard user may create such a task for themselves. The Run key is the fallback, and what
/// the installer writes: iTask turns that into the task when it next runs (<see cref="Migrate"/>).
/// </summary>
public static class StartupRegistration
{
    public const string SignInArg = "--signin";

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string ValueName = "iTask";

    // The installer's uninstall step deletes this name too. Per user: task names are machine-wide.
    private static string TaskName => $"iTask sign-in ({Environment.UserName})";

    /// <summary>Read each time, so it reflects changes made elsewhere (Task Scheduler, Task Manager).</summary>
    public static bool IsEnabled => TaskPath() is not null || (RunValue() is not null && !IsRunDisabled());

    public static void Set(bool enabled)
    {
        if (enabled)
        {
            if (CreateTask())
                SetRunValue(null);
            else
                SetRunValue($"\"{Environment.ProcessPath}\"");
        }
        else
        {
            DeleteTask();
            SetRunValue(null);
        }
    }

    /// <summary>Moves this copy's Run entry to a sign-in task. Leaves it alone if that fails, or if the user disabled it.</summary>
    public static void Migrate()
    {
        try
        {
            if (!string.Equals(RunValue(), $"\"{Environment.ProcessPath}\"", StringComparison.OrdinalIgnoreCase) || IsRunDisabled())
                return;
            if (!CreateTask())
                return;
            SetRunValue(null);
            Log.Info("Start with Windows: now a sign-in task instead of a Run entry (no wait after signing in).");
        }
        catch (Exception ex)
        {
            Log.Error("Could not move start-with-Windows to a task", ex);
        }
    }

    private static string? RunValue()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(ValueName) as string;
    }

    /// <summary>Switched off on Task Manager's Startup tab (an odd first byte means disabled).</summary>
    private static bool IsRunDisabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(ApprovedKey);
        return key?.GetValue(ValueName) is byte[] { Length: > 0 } state && (state[0] & 1) == 1;
    }

    private static void SetRunValue(string? value)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value is not null)
                key.SetValue(ValueName, value);
            else
                key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        catch (Exception ex)
        {
            Log.Error("Could not change the Run entry", ex);
        }
    }

    private static dynamic RootFolder()
    {
        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!)!;
        service.Connect();
        return service.GetFolder("\\");
    }

    /// <summary>The exe the (enabled) sign-in task starts, or null when there is none.</summary>
    private static string? TaskPath()
    {
        try
        {
            dynamic task = RootFolder().GetTask(TaskName);
            return (bool)task.Enabled ? (string)task.Path : null;
        }
        catch
        {
            return null; // no such task
        }
    }

    private static bool CreateTask()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            string sid = identity.User!.Value;
            string exe = System.Security.SecurityElement.Escape(Environment.ProcessPath!);
            // Tasks default to: below-normal priority, stopped after 3 days, not on battery. None of that here.
            string xml = $"""
                <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
                  <RegistrationInfo><Description>Starts iTask when you sign in. Turn it off in iTask Settings.</Description></RegistrationInfo>
                  <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>{sid}</UserId></LogonTrigger></Triggers>
                  <Principals><Principal id="Author"><UserId>{sid}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>
                  <Settings>
                    <MultipleInstancesPolicy>Parallel</MultipleInstancesPolicy>
                    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                    <IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>
                    <Enabled>true</Enabled>
                    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                    <Priority>4</Priority>
                  </Settings>
                  <Actions Context="Author"><Exec><Command>{exe}</Command><Arguments>{SignInArg}</Arguments></Exec></Actions>
                </Task>
                """;
            RootFolder().RegisterTask(TaskName, xml, 6 /* create or update */, null, null, 3 /* interactive token */, null);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Could not create the sign-in task", ex);
            return false;
        }
    }

    private static void DeleteTask()
    {
        try
        {
            RootFolder().DeleteTask(TaskName, 0);
        }
        catch (Exception ex)
        {
            if (TaskPath() is not null)
                Log.Error("Could not delete the sign-in task", ex);
        }
    }
}
