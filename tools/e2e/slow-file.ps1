<#
.SYNOPSIS
    Makes a file slow to open, for a check: the next program that opens it
    waits until the file is let go.

.DESCRIPTION
        . tools\e2e\slow-file.ps1
        $held = New-SlowFile <path> [-Milliseconds 5000]
        ...
        $held.Asked      # has anything tried to open it yet?
        $held.Release()  # let it go now

    Software that checks files as they are opened can hold up a program's
    first read of a file for a long time. This is how a check has that
    happen on purpose. The file is opened here and Windows is asked for an
    exclusive opportunistic lock on it: from then on, the next program that
    opens the file to read or write it is made to wait by Windows itself
    until this handle is closed. With -Milliseconds, the handle is closed
    that long after the first such open; without it, when Release is called.
    Asking whether the file is there, or how large it is, opens nothing and
    waits for nothing.

    It needs no administrator, and it is the Windows form of what the Mac's
    check does with a named pipe (scripts/test-panes.sh, "opening").

    A file somebody else has open cannot be held: New-SlowFile tries for a
    few seconds, for software that checks a file just after it was written,
    and then throws.
#>

$ErrorActionPreference = 'Stop'

if (-not ('UtopiaChecks.SlowFile' -as [type])) {
    # Windows PowerShell compiles this with an old compiler: nothing newer than C# 5 here.
    Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace UtopiaChecks
{
    public sealed class SlowFile : IDisposable
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(SafeFileHandle device, uint code, IntPtr input, uint inputSize, IntPtr output, uint outputSize, IntPtr returned, IntPtr overlapped);

        private const uint GenericRead = 0x80000000;
        private const uint ShareAll = 0x1 | 0x2 | 0x4;
        private const uint OpenExisting = 3;
        private const uint Overlapped = 0x40000000;
        // FSCTL_REQUEST_OPLOCK_LEVEL_1: the exclusive kind, which any other open breaks.
        private const uint RequestExclusiveLock = 0x00090000;
        private const int Pending = 997;

        private readonly SafeFileHandle file;
        private readonly ManualResetEvent asked = new ManualResetEvent(false);
        private readonly IntPtr overlapped;
        private readonly object gate = new object();
        private bool released;

        /// True once another program has tried to open the file.
        public bool Asked { get { return asked.WaitOne(0); } }

        /// millisecondsHeld: how long after the first open by another program
        /// the file is let go; negative for "when Release is called".
        public SlowFile(string path, int millisecondsHeld)
        {
            file = CreateFileW(path, GenericRead, ShareAll, IntPtr.Zero, OpenExisting, Overlapped, IntPtr.Zero);
            if (file.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            var native = new NativeOverlapped();
            native.EventHandle = asked.SafeWaitHandle.DangerousGetHandle();
            overlapped = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(NativeOverlapped)));
            Marshal.StructureToPtr(native, overlapped, false);
            // The request stays pending for as long as the lock is held, and
            // is completed, which sets the event, when another open breaks it.
            var done = DeviceIoControl(file, RequestExclusiveLock, IntPtr.Zero, 0, IntPtr.Zero, 0, IntPtr.Zero, overlapped);
            var error = Marshal.GetLastWin32Error();
            if (done || error != Pending)
            {
                file.Dispose();
                throw new Win32Exception(done ? 0 : error, "The file could not be held" + (done ? "." : ": " + new Win32Exception(error).Message));
            }
            if (millisecondsHeld >= 0)
            {
                var waiter = new Thread(delegate ()
                {
                    asked.WaitOne();
                    Thread.Sleep(millisecondsHeld);
                    Release();
                });
                waiter.IsBackground = true;
                waiter.Start();
            }
        }

        /// Lets the file go: whoever is waiting to open it gets it now.
        public void Release()
        {
            lock (gate)
            {
                if (released) return;
                released = true;
                file.Dispose();
            }
        }

        public void Dispose()
        {
            Release();
        }
    }
}
'@
}

function New-SlowFile {
    param([Parameter(Mandatory = $true)][string]$Path, [int]$Milliseconds = -1)
    $full = (Resolve-Path -LiteralPath $Path).Path
    $waited = [System.Diagnostics.Stopwatch]::StartNew()
    while ($true) {
        try { return New-Object UtopiaChecks.SlowFile($full, $Milliseconds) }
        catch {
            if ($waited.ElapsedMilliseconds -gt 5000) { throw "the file could not be held, so the check cannot make it slow: $full ($($_.Exception.InnerException.Message))" }
            Start-Sleep -Milliseconds 200
        }
    }
}
