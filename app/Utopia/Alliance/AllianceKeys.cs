using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Utopia.Alliance;

/// <summary>What went wrong with this copy's alliance key, in words.</summary>
internal sealed class AllianceKeyProblem(string message) : Exception(message);

/// <summary>
/// Where this copy's alliance key is kept. The key is made the first time it
/// is wanted and never leaves this PC: it lives in Windows' own store of
/// credentials for the account (Credential Manager shows it), or, for a
/// check run that has a folder of its own (UTOPIA_SUPPORT_DIR), in a file
/// there.
/// </summary>
internal static class AllianceKeys
{
    private sealed record Pair(string Private, string Public)
    {
        public bool IsSound => new[] { Private, Public }.All(part => part is { Length: 64 } && part.All(Uri.IsHexDigit));
    }

    private const string Target = "app.utopia.ide.alliance";
    private static Pair? known;

    private static string? TrialFile => AppPaths.IsTrial ? Path.Combine(AppPaths.SupportDirectory, "alliance-key.json") : null;

    /// <summary>This copy's key, as hex. Made on first use.</summary>
    /// <exception cref="AllianceKeyProblem">It could not be read, made or kept.</exception>
    public static (string Private, string Public) Identity()
    {
        if (known is not null) return (known.Private, known.Public);
        var file = TrialFile;
        var stored = file is not null ? ReadFile(file) : ReadCredential();
        var pair = stored;
        if (pair is null)
        {
            try { pair = Core.Call<Pair>("alliance.identity"); }
            catch (Exception error) when (error is CoreFailure or JsonException) { throw new AllianceKeyProblem("A key could not be made."); }
            if (!pair.IsSound) throw new AllianceKeyProblem("A key could not be made.");
            var data = JsonSerializer.SerializeToUtf8Bytes(new { @private = pair.Private, @public = pair.Public });
            if (file is not null) WriteFile(data, file); else WriteCredential(data);
        }
        known = pair;
        return (pair.Private, pair.Public);
    }

    private static Pair Decode(byte[] data)
    {
        try
        {
            if (JsonSerializer.Deserialize<Pair>(data, AllianceJson.Options) is { IsSound: true } pair) return pair;
        }
        catch (JsonException) { }
        throw new AllianceKeyProblem("This copy's alliance key is damaged.");
    }

    // ----- A file, for check runs -----

    private static Pair? ReadFile(string file)
    {
        if (!File.Exists(file)) return null;
        try { return Decode(File.ReadAllBytes(file)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new AllianceKeyProblem("This copy's alliance key could not be read.");
        }
    }

    private static void WriteFile(byte[] data, string file)
    {
        try { File.WriteAllBytes(file, data); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new AllianceKeyProblem("This copy's alliance key could not be saved.");
        }
    }

    // ----- Windows' credentials -----

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CREDENTIAL
    {
        public uint Flags;
        public uint Type;
        public string TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredReadW(string target, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWriteW(ref CREDENTIAL credential, uint flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr credential);

    private const uint Generic = 1;
    private const uint PersistLocalMachine = 2;
    private const int NotFound = 1168;

    private static Pair? ReadCredential()
    {
        if (!CredReadW(Target, Generic, 0, out var pointer))
        {
            var code = Marshal.GetLastWin32Error();
            if (code == NotFound) return null;
            // A key that is there but may not be read is not replaced by a new
            // one: that would silently end every alliance this copy is in.
            throw new AllianceKeyProblem($"Windows did not give this copy's alliance key: {new Win32Exception(code).Message}.");
        }
        try
        {
            var credential = Marshal.PtrToStructure<CREDENTIAL>(pointer);
            var data = new byte[credential.CredentialBlobSize];
            if (data.Length > 0) Marshal.Copy(credential.CredentialBlob, data, 0, data.Length);
            return Decode(data);
        }
        finally { CredFree(pointer); }
    }

    private static void WriteCredential(byte[] data)
    {
        var blob = Marshal.AllocHGlobal(data.Length);
        try
        {
            Marshal.Copy(data, 0, blob, data.Length);
            var credential = new CREDENTIAL
            {
                Type = Generic,
                TargetName = Target,
                Comment = "Utopia alliance key",
                CredentialBlobSize = (uint)data.Length,
                CredentialBlob = blob,
                // Kept on this PC, for this account, and not carried to others with a roaming profile.
                Persist = PersistLocalMachine,
                UserName = "identity",
            };
            if (!CredWriteW(ref credential, 0))
            {
                throw new AllianceKeyProblem($"Windows did not take this copy's alliance key: {new Win32Exception(Marshal.GetLastWin32Error()).Message}.");
            }
        }
        finally { Marshal.FreeHGlobal(blob); }
    }
}
