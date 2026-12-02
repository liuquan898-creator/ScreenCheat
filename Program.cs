namespace ScreenCheat;

internal static class Program
{
    private const string MutexName = @"Local\ScreenCheat.SingleInstance";
    private const string ExitEventName = @"Local\ScreenCheat.Exit";

    /// <summary>
    /// Arguments:
    /// <c>--on</c> / <c>--off</c>: if an instance is running, turn its protection on / off and return
    /// once the screen shows it (exit code 0, or 1 if it did not take effect); otherwise start with
    /// protection on / off, overriding the "enable on start" setting (on by default).
    /// <c>--status</c>: exit code 1 if protection is on, 0 if off, 2 if no instance is running.
    /// <c>--screenshot</c>: open the running instance's screenshot UI (exit code 0), or 2 if none is running.
    /// <c>--exit</c>: tell the running instance to quit, then return.
    /// <c>--capture &lt;file&gt; [--display N]</c>: save what the screen shows (all monitors, or display N)
    /// to a PNG / JPG / BMP without turning protection off; exit code 0 when saved, 1 otherwise.
    /// <c>--test-no-affinity</c>: verification only; overlays are created without the capture mark,
    /// so a screenshot shows whether they really are see-through.
    /// <c>--detached</c>: internal; added when a launch that shares a job with its launcher has
    /// Explorer start it again outside that job (see <see cref="JobEscape"/>). That first launch returns 0 at once.
    /// </summary>
    [STAThread]
    private static int Main(string[] args)
    {
        if (HasArg(args, "--exit"))
        {
            if (EventWaitHandle.TryOpenExisting(ExitEventName, out EventWaitHandle? running))
            {
                using (running)
                    running.Set();
            }
            return 0;
        }

        int captureAt = Array.FindIndex(args, arg => arg.Equals("--capture", StringComparison.OrdinalIgnoreCase));
        if (captureAt >= 0)
            return CaptureCommand.Run(args, captureAt);

        int? command = HasArg(args, "--status") ? CommandChannel.Status
            : HasArg(args, "--on") ? CommandChannel.On
            : HasArg(args, "--off") ? CommandChannel.Off
            : HasArg(args, "--screenshot") ? CommandChannel.Screenshot
            : null;
        if (command is int c && CommandChannel.TrySend(c, out bool active))
        {
            if (c == CommandChannel.Status)
                return active ? 1 : 0;
            if (c == CommandChannel.Screenshot)
                return 0;
            return active == (c == CommandChannel.On) ? 0 : 1;
        }
        if (command is CommandChannel.Status or CommandChannel.Screenshot)
            return 2;

        // About to become the resident instance. Started from inside a launcher's job it would be
        // ended along with the launcher (see JobEscape), so Explorer starts it again and this copy exits.
        bool taken = Mutex.TryOpenExisting(MutexName, out Mutex? other);
        other?.Dispose();
        if (!taken && !HasArg(args, JobEscape.DetachedArg) && JobEscape.SharesJob() && JobEscape.TryRelaunchOutside(args))
            return 0;

        using var singleInstance = new Mutex(initiallyOwned: true, MutexName, out bool isFirst);
        if (!isFirst)
        {
            // Called with a command, the caller is a script: answer with an exit code, not a dialog.
            if (command is not null)
                return 3;
            MessageBox.Show("ScreenCheat 已经在运行，请在系统托盘里找到它。", "ScreenCheat",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }

        ApplicationConfiguration.Initialize();
        using var exitRequested = new EventWaitHandle(false, EventResetMode.AutoReset, ExitEventName);
        bool? startEnabled = command == CommandChannel.On ? true : command == CommandChannel.Off ? false : null;
        using var app = new TrayApp(startEnabled, useAffinity: !HasArg(args, "--test-no-affinity"));
        RegisteredWaitHandle wait = ThreadPool.RegisterWaitForSingleObject(
            exitRequested, (_, _) => app.RequestExit(), null, Timeout.Infinite, executeOnlyOnce: true);
        try
        {
            Application.Run(app);
        }
        finally
        {
            wait.Unregister(null);
        }
        return 0;
    }

    private static bool HasArg(string[] args, string name) => args.Contains(name, StringComparer.OrdinalIgnoreCase);
}
