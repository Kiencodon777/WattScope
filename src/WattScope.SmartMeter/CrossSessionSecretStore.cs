using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using WattScope.Core.Constants;

namespace WattScope.SmartMeter;

public interface ISmartMeterSecretStore
{
    bool IsServiceMode { get; }
    void SaveSecret(string secretKey, string secretValue);
    string? LoadSecret(string secretKey);
    void DeleteSecret(string secretKey);
}

public sealed class CrossSessionSecretStore : ISmartMeterSecretStore
{
    private const string CredentialTargetPrefix = "WattScope:SmartMeter:";
    private static readonly byte[] DpapiEntropy = Encoding.UTF8.GetBytes("WattScope.SmartMeter.Secrets.v1");
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly string _secretsFilePath;
    private readonly object _fileLock = new();

    public bool IsServiceMode { get; }

    public CrossSessionSecretStore(bool? isServiceMode = null, string? secretsFilePath = null)
    {
        IsServiceMode = isServiceMode ?? IsRunningAsLocalSystem();
        if (!string.IsNullOrWhiteSpace(secretsFilePath))
        {
            _secretsFilePath = Path.GetFullPath(secretsFilePath);
        }
        else if (IsServiceMode)
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                WattScopePaths.AppFolderName);
            _secretsFilePath = Path.Combine(dir, WattScopePaths.SecretsFileName);
        }
        else
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                WattScopePaths.AppFolderName);
            _secretsFilePath = Path.Combine(dir, "user_" + WattScopePaths.SecretsFileName);
        }
    }

    public void SaveSecret(string secretKey, string secretValue)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(secretKey);
        ArgumentNullException.ThrowIfNull(secretValue);

        if (IsServiceMode)
        {
            SaveToDpapiFile(secretKey, secretValue, DataProtectionScope.LocalMachine, restrictAclToSystemAndAdmins: true);
            return;
        }

        if (TryWriteWindowsCredential(CredentialTargetPrefix + secretKey, secretValue))
        {
            return;
        }

        SaveToDpapiFile(secretKey, secretValue, DataProtectionScope.CurrentUser, restrictAclToSystemAndAdmins: false);
    }

    public string? LoadSecret(string secretKey)
    {
        if (string.IsNullOrWhiteSpace(secretKey))
        {
            return null;
        }

        if (IsServiceMode)
        {
            return LoadFromDpapiFile(secretKey, DataProtectionScope.LocalMachine);
        }

        if (TryReadWindowsCredential(CredentialTargetPrefix + secretKey, out var credValue))
        {
            return credValue;
        }

        return LoadFromDpapiFile(secretKey, DataProtectionScope.CurrentUser);
    }

    public void DeleteSecret(string secretKey)
    {
        if (string.IsNullOrWhiteSpace(secretKey))
        {
            return;
        }

        if (!IsServiceMode)
        {
            TryDeleteWindowsCredential(CredentialTargetPrefix + secretKey);
        }

        var scope = IsServiceMode ? DataProtectionScope.LocalMachine : DataProtectionScope.CurrentUser;
        DeleteFromDpapiFile(secretKey, scope, IsServiceMode);
    }

    private void SaveToDpapiFile(string key, string value, DataProtectionScope scope, bool restrictAclToSystemAndAdmins)
    {
        lock (_fileLock)
        {
            var dir = Path.GetDirectoryName(_secretsFilePath)!;
            Directory.CreateDirectory(dir);

            var map = ReadSecretsMapUnsafe(scope);
            map[key] = value;

            var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(map, JsonOptions);
            var protectedBytes = ProtectedData.Protect(jsonBytes, DpapiEntropy, scope);

            var tempPath = _secretsFilePath + ".tmp";
            File.WriteAllBytes(tempPath, protectedBytes);
            File.Move(tempPath, _secretsFilePath, overwrite: true);
            if (restrictAclToSystemAndAdmins)
            {
                ApplyStrictFileAcl(_secretsFilePath);
            }
        }
    }

    private string? LoadFromDpapiFile(string key, DataProtectionScope scope)
    {
        lock (_fileLock)
        {
            var map = ReadSecretsMapUnsafe(scope);
            return map.TryGetValue(key, out var val) ? val : null;
        }
    }

    private void DeleteFromDpapiFile(string key, DataProtectionScope scope, bool restrictAcl)
    {
        lock (_fileLock)
        {
            if (!File.Exists(_secretsFilePath))
            {
                return;
            }

            var map = ReadSecretsMapUnsafe(scope);
            if (!map.Remove(key))
            {
                return;
            }

            var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(map, JsonOptions);
            var protectedBytes = ProtectedData.Protect(jsonBytes, DpapiEntropy, scope);
            File.WriteAllBytes(_secretsFilePath, protectedBytes);
            if (restrictAcl)
            {
                ApplyStrictFileAcl(_secretsFilePath);
            }
        }
    }

    private Dictionary<string, string> ReadSecretsMapUnsafe(DataProtectionScope scope)
    {
        if (!File.Exists(_secretsFilePath))
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        try
        {
            var cipherBytes = File.ReadAllBytes(_secretsFilePath);
            if (cipherBytes.Length == 0)
            {
                return new Dictionary<string, string>(StringComparer.Ordinal);
            }

            var plainBytes = ProtectedData.Unprotect(cipherBytes, DpapiEntropy, scope);
            return JsonSerializer.Deserialize<Dictionary<string, string>>(plainBytes, JsonOptions)
                ?? new Dictionary<string, string>(StringComparer.Ordinal);
        }
        catch
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    private static void ApplyStrictFileAcl(string filePath)
    {
        if (!IsElevatedOrLocalSystem())
        {
            // When running unprivileged (e.g., non-Admin test suite exercising LocalMachine DPAPI),
            // stripping the file owner's own DACL access would lock out subsequent LoadSecret/File.Move calls.
            return;
        }

        try
        {
            var info = new FileInfo(filePath);
            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

            var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var adminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);

            security.AddAccessRule(new FileSystemAccessRule(systemSid, FileSystemRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(adminsSid, FileSystemRights.FullControl, AccessControlType.Allow));

            info.SetAccessControl(security);
        }
        catch (PrivilegeNotHeldException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static bool IsElevatedOrLocalSystem()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (identity.User?.IsWellKnown(WellKnownSidType.LocalSystemSid) == true)
            {
                return true;
            }

            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsRunningAsLocalSystem()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.User?.IsWellKnown(WellKnownSidType.LocalSystemSid) == true;
        }
        catch
        {
            return false;
        }
    }

    #region Windows Credential Manager P/Invoke (advapi32.dll)

    private const uint CredTypeGeneric = 1;
    private const uint CredPersistLocalMachine = 2;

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

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWriteW([In] ref CREDENTIAL userCredential, [In] uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredReadW(string target, uint type, uint reservedFlag, out IntPtr credentialPtr);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDeleteW(string target, uint type, uint flags);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern void CredFree([In] IntPtr cred);

    private static bool TryWriteWindowsCredential(string targetName, string secret)
    {
        var bytes = Encoding.UTF8.GetBytes(secret);
        var blobPtr = Marshal.AllocCoTaskMem(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, blobPtr, bytes.Length);
            var cred = new CREDENTIAL
            {
                Type = CredTypeGeneric,
                TargetName = targetName,
                CredentialBlobSize = (uint)bytes.Length,
                CredentialBlob = blobPtr,
                Persist = CredPersistLocalMachine,
                UserName = "WattScope"
            };
            return CredWriteW(ref cred, 0);
        }
        catch
        {
            return false;
        }
        finally
        {
            Marshal.FreeCoTaskMem(blobPtr);
        }
    }

    private static bool TryReadWindowsCredential(string targetName, out string? secret)
    {
        secret = null;
        if (!CredReadW(targetName, CredTypeGeneric, 0, out var credPtr))
        {
            return false;
        }

        try
        {
            var cred = Marshal.PtrToStructure<CREDENTIAL>(credPtr);
            if (cred.CredentialBlob == IntPtr.Zero || cred.CredentialBlobSize == 0)
            {
                secret = string.Empty;
                return true;
            }

            var bytes = new byte[cred.CredentialBlobSize];
            Marshal.Copy(cred.CredentialBlob, bytes, 0, bytes.Length);
            secret = Encoding.UTF8.GetString(bytes);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            CredFree(credPtr);
        }
    }

    private static void TryDeleteWindowsCredential(string targetName)
    {
        try
        {
            CredDeleteW(targetName, CredTypeGeneric, 0);
        }
        catch
        {
        }
    }

    #endregion
}
