using System.Runtime.InteropServices;
using System.Text;
using WSR.Core.Models;

namespace WSR.Windows.Services;

public interface IApiCredentialStore
{
    string? ReadApiKey(AIProvider provider);
    void WriteApiKey(AIProvider provider, string apiKey);
    void DeleteApiKey(AIProvider provider);
}

public sealed class WindowsCredentialStore : IApiCredentialStore
{
    private const int CredentialTypeGeneric = 1;
    private const int CredentialPersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;
    private const string TargetPrefix = "WSR.WindowsSoundRecorder";

    public string? ReadApiKey(AIProvider provider)
    {
        if (!CredRead(TargetName(provider), CredentialTypeGeneric, 0, out var credentialPointer))
        {
            return null;
        }

        try
        {
            var credential = Marshal.PtrToStructure<Credential>(credentialPointer);
            if (credential.CredentialBlob == IntPtr.Zero || credential.CredentialBlobSize == 0)
            {
                return null;
            }

            var bytes = new byte[credential.CredentialBlobSize];
            Marshal.Copy(credential.CredentialBlob, bytes, 0, bytes.Length);
            return Encoding.Unicode.GetString(bytes).TrimEnd('\0');
        }
        finally
        {
            CredFree(credentialPointer);
        }
    }

    public void WriteApiKey(AIProvider provider, string apiKey)
    {
        var secretBytes = Encoding.Unicode.GetBytes(apiKey);
        var credential = new Credential
        {
            AttributeCount = 0,
            Attributes = IntPtr.Zero,
            Comment = "WSR Windows Sound Recorder API key",
            CredentialBlob = Marshal.StringToCoTaskMemUni(apiKey),
            CredentialBlobSize = secretBytes.Length,
            Persist = CredentialPersistLocalMachine,
            TargetAlias = null,
            TargetName = TargetName(provider),
            Type = CredentialTypeGeneric,
            UserName = Environment.UserName
        };

        try
        {
            if (!CredWrite(ref credential, 0))
            {
                throw new InvalidOperationException($"Could not save credential. Win32 error {Marshal.GetLastWin32Error()}.");
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(credential.CredentialBlob);
        }
    }

    public void DeleteApiKey(AIProvider provider)
    {
        if (CredDelete(TargetName(provider), CredentialTypeGeneric, 0))
        {
            return;
        }

        var error = Marshal.GetLastWin32Error();
        if (error != ErrorNotFound)
        {
            throw new InvalidOperationException($"Could not delete credential. Win32 error {error}.");
        }
    }

    private static string TargetName(AIProvider provider)
    {
        return $"{TargetPrefix}.{provider.ToWireValue()}";
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, int type, int reservedFlag, out IntPtr credentialPtr);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWrite(ref Credential userCredential, int flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDelete(string target, int type, int flags);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern void CredFree(IntPtr buffer);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public int Flags;
        public int Type;
        public string TargetName;
        public string? Comment;
        public long LastWritten;
        public int CredentialBlobSize;
        public IntPtr CredentialBlob;
        public int Persist;
        public int AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string UserName;
    }
}
