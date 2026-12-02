using System.Runtime.InteropServices;
using Microsoft.CSharp.RuntimeBinder;
using static ScreenCheat.NativeMethods;

namespace ScreenCheat;

/// <summary>
/// Keeps the resident instance from being ended along with whoever started it. Some launchers
/// put their child processes in a job object and end the whole job when they are done; Claude
/// desktop does, one job per session inside one for the whole app. A ScreenCheat started from
/// there goes with it: no error, no crash record, the screen just stops being protected. So an
/// instance about to become the resident one checks whether it shares a job with other
/// processes, and if it does, has Explorer start it again and lets this copy exit.
/// </summary>
/// <remarks>
/// Starting the copy with CREATE_BREAKAWAY_FROM_JOB is not enough: that leaves only the innermost
/// job (the session's), not the app-wide one around it. A process started by Explorer is in a job
/// of its own, the same as one started from the Startup folder at sign-in.
/// </remarks>
internal static class JobEscape
{
    /// <summary>Marks the copy started outside the job, so it never tries to leave again.</summary>
    public const string DetachedArg = "--detached";

    private static readonly Guid ShellWindowsClsid = new("9BA05972-F6A8-11CF-A442-00A0C90A8F39");
    private const int CSIDL_DESKTOP = 0;
    private const int SWC_DESKTOP = 8;
    private const int SWFO_NEEDDISPATCH = 1;

    /// <summary>True if this process is in a job object together with other processes.</summary>
    public static bool SharesJob()
    {
        if (!IsProcessInJob(GetCurrentProcess(), IntPtr.Zero, out bool inJob) || !inJob)
            return false;
        uint size = (uint)Marshal.SizeOf<JOBOBJECT_BASIC_PROCESS_ID_LIST>();
        if (QueryInformationJobObject(IntPtr.Zero, JobObjectBasicProcessIdList, out JOBOBJECT_BASIC_PROCESS_ID_LIST list, size, out _))
            return list.NumberOfAssignedProcesses > 1;
        // The list has room for one id: either it did not fit, so there are others, or the job
        // cannot be asked. Trying to leave is harmless in both cases.
        return true;
    }

    /// <summary>
    /// Has Explorer start this program again with the same arguments plus <see cref="DetachedArg"/>.
    /// False if Explorer could not be asked; the caller then carries on where it is.
    /// </summary>
    /// <param name="args">This launch's arguments: flags, none of which contains a space.</param>
    public static bool TryRelaunchOutside(string[] args)
    {
        string? exe = Environment.ProcessPath;
        if (exe is null)
            return false;
        try
        {
            // The desktop's automation object lives in Explorer, so ShellExecute called on it runs
            // there and the new process is Explorer's child, not ours.
            Type? type = Type.GetTypeFromCLSID(ShellWindowsClsid);
            if (type is null)
                return false;
            dynamic windows = Activator.CreateInstance(type)!;
            int hwnd = 0;
            dynamic desktop = windows.FindWindowSW(CSIDL_DESKTOP, null, SWC_DESKTOP, ref hwnd, SWFO_NEEDDISPATCH);
            desktop.Document.Application.ShellExecute(exe, string.Join(' ', args.Append(DetachedArg)), Path.GetDirectoryName(exe), "open", SW_SHOW);
            return true;
        }
        catch (Exception e) when (e is COMException or RuntimeBinderException or InvalidCastException or UnauthorizedAccessException)
        {
            // No Explorer to ask (it is restarting, or another shell is in use).
            return false;
        }
    }
}
