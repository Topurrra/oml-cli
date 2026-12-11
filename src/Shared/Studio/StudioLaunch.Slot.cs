using System.Text;

namespace OmlCli.Shared.Studio;

static partial class StudioLaunch
{
    // How long to wait for Service Studio to open a module.
    public static int OpenWaitSeconds =>
        int.TryParse(
            InternalEnv.Get(InternalEnv.OpenWaitSeconds),
            System.Globalization.CultureInfo.InvariantCulture,
            out var s) && s > 0 ? s : 180;

    sealed class Held(Mutex mutex) : IDisposable
    {
        public void Dispose()
        {
            try { mutex.ReleaseMutex(); } catch (ApplicationException) { }   // not the owner (another thread): the process end releases it
            mutex.Dispose();
        }
    }

    // The launch slot, or null with `refusal` set when another launch is starting, or when this launch starts a new
    // Service Studio and the machine had LaunchLimit starts in LaunchWindow. fileOpen: the launch opens a .oml file
    // (OpenFile), which starts Service Studio only when none of its install runs (StartsStudio, checked with the mutex
    // held); false: oml studio start, always a start. A start is counted when its slot is taken. Dispose the slot on
    // the thread that took it.
    public static IDisposable? Begin(out string? refusal, bool fileOpen, string? program = null)
    {
        const string name = "oml-studio-launch";
        // A stand-in host (a test's fake, a program that is not OutSystems' Service Studio) never touches the machine's
        // record or lock: it has a record and a lock of its own, tied to this process's temp folder (a test's own work
        // folder).
        lastLaunchFake = IsFakeHost(program ?? (fileOpen ? OpenerProgram() : null));
        var mutex = new Mutex(false, @"Global\" + (lastLaunchFake ? FakeScope() : name));
        bool got;
        try { got = mutex.WaitOne(0); }
        catch (AbandonedMutexException) { got = true; }   // the process that held it ended: the slot is free
        if (!got)
        {
            mutex.Dispose();
            refusal =
                "Another launch of Service Studio is starting on this machine (oml allows one at a time). Wait for it to finish, then run this again.";
            return null;
        }
        var slot = new Held(mutex);
        if ((!fileOpen || StartsStudio()) && LaunchRecordRefusal(name, fileOpen, lastLaunchFake) is { } tooMany)
        {
            slot.Dispose();
            refusal = tooMany;
            return null;
        }
        refusal = null;
        return slot;
    }

    // Counts this launch in the machine's launch record, or returns the refusal when LaunchLimit launches happened in
    // the last LaunchWindow. Called with the launch mutex held. The record is %ProgramData%\oml-cli\<name>.txt (every
    // Windows user of the machine), or %LOCALAPPDATA%\oml-cli\<name>.txt when Windows does not let this user write that
    // one. A record another program holds open is waited for (about 3 s), then refused: it never sends the count
    // elsewhere. When no folder can hold it at all, the launch goes ahead under the mutex alone.
    static string? LaunchRecordRefusal(string name, bool fileOpen, bool fake)
    {
        var now = DateTime.UtcNow;
        string[] folders = fake ? [FakeRecordFolder()]
            : [
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "oml-cli"),
                Locations.OmlFolder];
        foreach (var folder in folders)
        {
            var file = Path.Combine(folder, name + ".txt");
            FileStream? stream;
            try
            {
                Directory.CreateDirectory(folder);
                stream = OpenRecord(file);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException
                or System.Security.SecurityException)
            { continue; }   // this user cannot write here: the next folder
            if (stream is null)
                return $"The launch record {file} is held open by another program, so oml cannot count this launch and does not launch Service Studio. Close that program (or wait a moment), then run this again; or open the file in Service Studio yourself and run with the module name.";
            try
            {
                using (stream)
                {
                    using var copy = new MemoryStream();
                    stream.CopyTo(copy);
                    // One UTC time (ticks) per line; a time from the future (a clock set back) is dropped.
                    var recent =
                        Encoding.ASCII.GetString(copy.ToArray())
                            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                        .Select(
                            line =>
                                long.TryParse(line, System.Globalization.CultureInfo.InvariantCulture, out var ticks)
                                && ticks > 0 && ticks < DateTime.MaxValue.Ticks ? new DateTime(ticks, DateTimeKind.Utc)
                                : DateTime.MinValue)
                        .Where(t => t > now - LaunchWindow && t <= now.AddMinutes(1)).OrderBy(t => t).ToList();
                    if (recent.Count >= LaunchLimit)
                    {
                        return LimitText(
                            recent.Count,
                            (recent[recent.Count - LaunchLimit] + LaunchWindow).ToLocalTime(),
                            fileOpen,
                            fileOpen && OperatingSystem.IsWindows() ? OpenerFolder() : null);
                    }
                    recent.Add(now);
                    var text = Encoding.ASCII.GetBytes(string.Join("\n", recent.Select(t => t.Ticks)) + "\n");
                    stream.SetLength(0);
                    stream.Position = 0;
                    stream.Write(text);
                    return null;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return $"oml could not count this launch in {file} ({e.Message}), so it does not launch Service Studio. Check that the disk has room and the file can be written, then run this again; or open the file in Service Studio yourself and run with the module name.";
            }
        }
        return null;
    }

    // The limit's refusal. oml studio start: start Service Studio by hand. A file open counts only when no Service
    // Studio of the install that opens .oml files runs (StartsStudio), so the text names that install (opener) and says
    // to open the file by hand; it never claims that a running Service Studio would take the file (it may run from
    // another install). opener null (no install found, or not Windows): StartsStudio could not check, so the text says
    // that, not "none runs".
    internal static string LimitText(int count, DateTime freeLocal, bool fileOpen, string? opener)
    {
        var head =
            $"Service Studio was launched {count} times on this machine in the last {LaunchWindow.TotalMinutes:0} minutes, the most oml allows; oml starts it again after {freeLocal:HH:mm} (local time). ";
        var why = opener is null
            ? "This open counts as a start of a new Service Studio: oml could not check which Service Studio runs (it found no install that opens .oml files)."
            : $"This open would start a new Service Studio: none of the install that opens .oml files ({opener}) runs.";
        return head + (fileOpen
            ? why
                + " Until then open the file in Service Studio yourself, then run with the module name. The limit guards against a loop of launches."
            : "Until then start Service Studio yourself (the Start-menu shortcut from oml studio setup). The limit guards against a loop of launches.");
    }

    // The record opened for this launch alone. A sharing violation (another process has it open) is retried for about 3
    // s, then null. Access problems throw: the caller tries the next folder.
    static FileStream? OpenRecord(string file)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException e) when (e is not (DirectoryNotFoundException or PathTooLongException)
                && (e.HResult & 0xFFFF) is 32 or 33)
            {
                if (attempt >= 30) return null;
                Thread.Sleep(100);
            }
        }
    }
}
