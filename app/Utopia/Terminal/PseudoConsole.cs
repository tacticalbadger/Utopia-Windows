using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Utopia.Terminal;

/// <summary>
/// A program running in a pseudo-console (ConPTY): Windows' way of giving
/// a program a terminal that is not a console window. What the program
/// prints comes out as bytes with escape sequences in them, and what is
/// written here is what it reads as typed. It needs no window, so a worker
/// in an alliance runs Claude Code in one for a prime that is elsewhere.
/// </summary>
internal sealed class PseudoConsole : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct COORD
    {
        public short X;
        public short Y;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOEX
    {
        public STARTUPINFO StartupInfo;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, IntPtr attributes, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int CreatePseudoConsole(COORD size, SafeFileHandle input, SafeFileHandle output, uint flags, out IntPtr console);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int ResizePseudoConsole(IntPtr console, COORD size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void ClosePseudoConsole(IntPtr console);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previous, IntPtr returned);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void DeleteProcThreadAttributeList(IntPtr list);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(string? application, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        bool inheritHandles, uint flags, IntPtr environment, string? directory, ref STARTUPINFOEX startup, out PROCESS_INFORMATION information);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr process, out uint code);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(IntPtr process, uint code);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    private static readonly IntPtr PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE = 0x00020016;

    private IntPtr console;
    private IntPtr process;
    private readonly FileStream input;
    private readonly FileStream output;
    private readonly object gate = new();
    private bool closed;
    // What is typed, waiting for the thread that writes it to the program: see Write.
    private readonly System.Collections.Concurrent.BlockingCollection<byte[]> typed = [];

    public int ProcessId { get; }

    /// <summary>What the program printed. Raised on a thread of its own, in order.</summary>
    public event Action<byte[]>? Output;

    /// <summary>The program ended, with its exit code. Raised once, on a thread of its own, after its last output.</summary>
    public event Action<int>? Exited;

    private PseudoConsole(IntPtr console, IntPtr process, int processId, FileStream input, FileStream output)
    {
        this.console = console;
        this.process = process;
        ProcessId = processId;
        this.input = input;
        this.output = output;
    }

    /// <summary>
    /// Starts a program in a pseudo-console of a size. The command line is
    /// as Windows takes one: the program, then its arguments, each quoted
    /// where it has to be (<see cref="CommandLine"/> makes one).
    /// </summary>
    /// <exception cref="Win32Exception">Windows could not start it; the message says why.</exception>
    public static PseudoConsole Start(string commandLine, string? directory, IReadOnlyDictionary<string, string> environment, int cols, int rows)
    {
        if (!CreatePipe(out var inputRead, out var inputWrite, IntPtr.Zero, 0)) throw new Win32Exception();
        if (!CreatePipe(out var outputRead, out var outputWrite, IntPtr.Zero, 0))
        {
            inputRead.Dispose();
            inputWrite.Dispose();
            throw new Win32Exception();
        }
        var size = new COORD { X = (short)Math.Clamp(cols, 2, 1000), Y = (short)Math.Clamp(rows, 1, 1000) };
        var result = CreatePseudoConsole(size, inputRead, outputWrite, 0, out var console);
        // The pseudo-console has its own copies of these two ends now.
        inputRead.Dispose();
        outputWrite.Dispose();
        if (result != 0)
        {
            inputWrite.Dispose();
            outputRead.Dispose();
            throw new Win32Exception(result);
        }

        var list = IntPtr.Zero;
        var block = IntPtr.Zero;
        try
        {
            var listSize = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref listSize);
            list = Marshal.AllocHGlobal(listSize);
            if (!InitializeProcThreadAttributeList(list, 1, 0, ref listSize)) throw new Win32Exception();
            if (!UpdateProcThreadAttribute(list, 0, PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE, console, IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
            {
                throw new Win32Exception();
            }
            var startup = new STARTUPINFOEX { lpAttributeList = list };
            startup.StartupInfo.cb = Marshal.SizeOf<STARTUPINFOEX>();
            // STARTF_USESTDHANDLES with no handles: the program reads and
            // writes the pseudo-console and nothing else. Without it, when
            // Utopia itself was started with its output sent to a file or a
            // pipe, the program would write there and not to the terminal.
            startup.StartupInfo.dwFlags = 0x00000100;
            block =Marshal.StringToHGlobalUni(EnvironmentBlock(environment));
            var line = new StringBuilder(commandLine);
            if (!CreateProcessW(null, line, IntPtr.Zero, IntPtr.Zero, false, EXTENDED_STARTUPINFO_PRESENT | CREATE_UNICODE_ENVIRONMENT,
                    block, string.IsNullOrEmpty(directory) ? null : directory, ref startup, out var information))
            {
                throw new Win32Exception();
            }
            CloseHandle(information.hThread);
            var pty = new PseudoConsole(console, information.hProcess, information.dwProcessId,
                new FileStream(inputWrite, FileAccess.Write, 1, isAsync: false),
                new FileStream(outputRead, FileAccess.Read, 4096, isAsync: false));
            console = IntPtr.Zero;
            pty.Watch();
            return pty;
        }
        catch
        {
            if (console != IntPtr.Zero) ClosePseudoConsole(console);
            inputWrite.Dispose();
            outputRead.Dispose();
            throw;
        }
        finally
        {
            if (list != IntPtr.Zero)
            {
                DeleteProcThreadAttributeList(list);
                Marshal.FreeHGlobal(list);
            }
            if (block != IntPtr.Zero) Marshal.FreeHGlobal(block);
        }
    }

    /// <summary>The environment as Windows takes it: "NAME=value" one after another, sorted, each ended by a NUL, and one more NUL.</summary>
    private static string EnvironmentBlock(IReadOnlyDictionary<string, string> environment)
    {
        var block = new StringBuilder();
        foreach (var (name, value) in environment.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (name.Length == 0 || name.Contains('\0') || value.Contains('\0')) continue;
            block.Append(name).Append('=').Append(value).Append('\0');
        }
        return block.Append('\0').ToString();
    }

    private void Watch()
    {
        var reader = new Thread(() =>
        {
            var buffer = new byte[16384];
            try
            {
                while (true)
                {
                    var read = output.Read(buffer, 0, buffer.Length);
                    if (read <= 0) break;
                    Output?.Invoke(buffer[..read]);
                }
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            catch (OperationCanceledException) { }
        })
        { IsBackground = true, Name = "terminal output" };
        reader.Start();

        var writer = new Thread(() =>
        {
            try
            {
                foreach (var bytes in typed.GetConsumingEnumerable())
                {
                    lock (gate)
                    {
                        if (closed) break;
                    }
                    input.Write(bytes);
                    input.Flush();
                }
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            finally
            {
                // The pipe is this thread's to close: nobody else writes to it.
                try { input.Dispose(); } catch (IOException) { }
            }
        })
        { IsBackground = true, Name = "terminal input" };
        writer.Start();

        var waiter = new Thread(() =>
        {
            var handle = process;
            WaitForSingleObject(handle, 0xFFFFFFFF);
            GetExitCodeProcess(handle, out var code);
            // Closing the pseudo-console lets what the program printed last come out, and ends the output.
            // The reader is still reading while it closes; a pseudo-console waits for that.
            IntPtr toClose;
            lock (gate)
            {
                toClose = console;
                console = IntPtr.Zero;
            }
            if (toClose != IntPtr.Zero) ClosePseudoConsole(toClose);
            reader.Join(3000);
            Exited?.Invoke(unchecked((int)code));
        })
        { IsBackground = true, Name = "terminal exit" };
        waiter.Start();
    }

    /// <summary>
    /// What the program reads as typed. It is handed to a thread of the
    /// pseudo-console's own, which writes it, in the order it was given.
    /// The pipe takes no more than the console at its far end has read,
    /// which is some hundreds of thousands of characters a second: written
    /// from the window's thread, a megabyte pasted held the whole window
    /// for two seconds, and eight for twenty-five.
    /// </summary>
    public void Write(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0) return;
        lock (gate)
        {
            if (closed) return;
        }
        try { typed.Add(bytes.ToArray()); }
        // Closed in that moment: there is nobody to type to.
        catch (InvalidOperationException) { }
    }

    public void Resize(int cols, int rows)
    {
        lock (gate)
        {
            if (console == IntPtr.Zero) return;
            ResizePseudoConsole(console, new COORD { X = (short)Math.Clamp(cols, 2, 1000), Y = (short)Math.Clamp(rows, 1, 1000) });
        }
    }

    public bool HasExited => process == IntPtr.Zero || WaitForSingleObject(process, 0) == 0;

    /// <summary>
    /// Ends the program and everything it started in the pseudo-console, as
    /// closing a console window would: the programs are told the console is
    /// going, and one that has not gone after <paramref name="grace"/>
    /// milliseconds is ended outright. It does not wait: the end is
    /// reported through <see cref="Exited"/> as any other.
    /// </summary>
    public void Kill(int grace = 300)
    {
        IntPtr toClose;
        lock (gate)
        {
            toClose = console;
            console = IntPtr.Zero;
        }
        var handle = process;
        var ending = new Thread(() =>
        {
            if (toClose != IntPtr.Zero) ClosePseudoConsole(toClose);
            if (handle != IntPtr.Zero && WaitForSingleObject(handle, (uint)Math.Max(0, grace)) != 0) TerminateProcess(handle, 1);
        })
        { IsBackground = true, Name = "terminal close" };
        ending.Start();
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (closed) return;
            closed = true;
        }
        Kill();
        // Nothing more is taken to be typed. The thread that writes closes the
        // pipe when it sees this, or when the console at the far end has gone.
        typed.CompleteAdding();
        // The output is left to the reader, which ends when the pseudo-console has closed.
    }
}

/// <summary>Command lines as Windows takes them.</summary>
internal static class CommandLine
{
    /// <summary>One argument, quoted if it has to be, so that the program finds exactly this text.</summary>
    public static string Quote(string argument)
    {
        if (argument.Length > 0 && !argument.Any(c => c is ' ' or '\t' or '"' or '\n' or '\r')) return argument;
        return Utopia.Alliance.RunRules.WindowsQuoted(argument);
    }

    /// <summary>
    /// The command line that runs a program with arguments. A batch file
    /// (.cmd, .bat: what npm installs a program as) is not a program, and is
    /// run by the command interpreter.
    /// </summary>
    public static string For(string program, IEnumerable<string> arguments)
    {
        var ending = Path.GetExtension(program).ToLowerInvariant();
        if (ending is ".cmd" or ".bat")
        {
            var interpreter = Environment.GetEnvironmentVariable("ComSpec") is { Length: > 0 } named ? named : "cmd.exe";
            // The interpreter has no way to be given a quotation mark inside
            // an argument: one would end the argument early, and what
            // followed it would be read as commands. So each becomes an
            // apostrophe, and every argument is quoted, which makes the
            // interpreter's other special characters plain text.
            var parts = new[] { program }.Concat(arguments).Select(part => "\"" + part.Replace('"', '\'').Replace("\r", " ").Replace("\n", " ") + "\"");
            // The interpreter takes everything after /c as it is, when it is wrapped in one more pair of quotation marks.
            return $"{Quote(interpreter)} /d /s /c \"{string.Join(' ', parts)}\"";
        }
        return string.Join(' ', new[] { program }.Concat(arguments).Select(Quote));
    }
}
