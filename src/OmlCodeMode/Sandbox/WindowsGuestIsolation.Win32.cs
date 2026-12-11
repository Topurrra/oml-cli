using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;
using OmlCodeMode.Errors;
namespace OmlCodeMode.Sandbox;

internal static partial class WindowsGuestIsolation
{
    private const uint TOKEN_ALL_ACCESS = 0x000F01FF;

    // ACLs
    private const uint FILE_READ_EXECUTE = 0x001200A9; // FileSystemRights.ReadAndExecute | Synchronize
    private const uint FILE_MODIFY = 0x001301BF;       // FileSystemRights.Modify | Synchronize
    private const uint DACL_SECURITY_INFORMATION = 0x00000004;
    private const int GRANT_ACCESS = 1;
    private const int REVOKE_ACCESS = 4;
    private const byte INHERITED_ACE = 0x10;
    private const uint SUB_CONTAINERS_AND_OBJECTS_INHERIT = 0x3;
    private const int TRUSTEE_IS_SID = 0;
    private const int AclSizeInformation = 2;
    private const byte ACCESS_ALLOWED_ACE_TYPE = 0;
    private const byte OBJECT_INHERIT_ACE = 0x1;
    private const byte CONTAINER_INHERIT_ACE = 0x2;

    // Registry (read-only)
    private static readonly nint HKEY_CURRENT_USER = unchecked((nint)(int)0x80000001);
    private static readonly nint HKEY_LOCAL_MACHINE = unchecked((nint)(int)0x80000002);
    private const uint KEY_READ = 0x00020019;
    private const uint KEY_WOW64_64KEY = 0x0100;
    private const uint KEY_WOW64_32KEY = 0x0200;
    private const uint RRF_RT_REG_SZ = 0x00000002;

    // Named pipes
    internal const uint PIPE_ACCESS_INBOUND = 0x1;
    internal const uint PIPE_ACCESS_OUTBOUND = 0x2;
    internal const uint FILE_FLAG_FIRST_PIPE_INSTANCE = 0x00080000;
    internal const uint FILE_FLAG_OVERLAPPED = 0x40000000;
    internal const uint PIPE_REJECT_REMOTE_CLIENTS = 0x8;
    internal const uint GENERIC_READ = 0x80000000;
    internal const uint GENERIC_WRITE = 0x40000000;
    internal const uint OPEN_EXISTING = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct TRUSTEE_W
    {
        public nint pMultipleTrustee;
        public int MultipleTrusteeOperation;
        public int TrusteeForm;
        public int TrusteeType;
        public nint ptstrName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EXPLICIT_ACCESS_W
    {
        public uint grfAccessPermissions;
        public int grfAccessMode;
        public uint grfInheritance;
        public TRUSTEE_W Trustee;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ACL_SIZE_INFORMATION
    {
        public uint AceCount;
        public uint AclBytesInUse;
        public uint AclBytesFree;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ACE_HEADER
    {
        public byte AceType;
        public byte AceFlags;
        public ushort AceSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SECURITY_ATTRIBUTES
    {
        public uint nLength;
        public nint lpSecurityDescriptor;
        public int bInheritHandle;
    }

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial uint GetNamedSecurityInfoW(
        string name, int objectType, uint securityInfo, nint* owner, nint* group, nint* dacl, nint* sacl, nint* sd);

    [LibraryImport("advapi32.dll")]
    private static unsafe partial uint SetEntriesInAclW(
        uint count, EXPLICIT_ACCESS_W* entries, nint oldAcl, nint* newAcl);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static unsafe partial int GetAclInformation(nint acl, void* info, uint length, int infoClass);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static unsafe partial int GetAce(nint acl, uint index, nint* ace);

    [LibraryImport("advapi32.dll")]
    private static partial int EqualSid(nint sid1, nint sid2);

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial int RegOpenKeyExW(nint key, string subKey, uint options, uint desired, nint* result);

    [LibraryImport("advapi32.dll")]
    private static unsafe partial int RegEnumKeyExW(
        nint key, uint index, char* name, uint* nameLength, nint reserved, nint cls, nint clsLength, nint lastWrite);

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial int RegGetValueW(
        nint key, string? subKey, string? value, uint flags, nint type, void* data, uint* dataLength);

    [LibraryImport("advapi32.dll")]
    private static partial int RegCloseKey(nint key);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    internal static unsafe partial nint CreateNamedPipeW(
        string name,
            uint openMode,
            uint pipeMode,
            uint maxInstances,
            uint outBufferSize,
            uint inBufferSize,
            uint defaultTimeout,
            SECURITY_ATTRIBUTES* sa);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    internal static partial nint CreateFileW(
        string name, uint access, uint share, nint sa, uint disposition, uint flags, nint template);

    /// <summary>Owner-only security descriptor for the guest pipes. Caller LocalFrees it.</summary>
    internal static unsafe nint OwnerOnlySecurityDescriptor()
    {
        nint sd;
        if (ConvertStringSecurityDescriptorToSecurityDescriptorW("D:P(A;;GA;;;OW)", 1, &sd, 0) == 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        return sd;
    }

    internal static void FreeLocal(nint mem) => LocalFree(mem);

    [StructLayout(LayoutKind.Sequential)]
    private struct OBJECT_ATTRIBUTES
    {
        public uint Length;
        public nint RootDirectory;
        public nint ObjectName;
        public uint Attributes;
        public nint SecurityDescriptor;
        public nint SecurityQualityOfService;
    }

    [LibraryImport("ntdll.dll")]
    private static unsafe partial int NtCreateLowBoxToken(
        nint* tokenHandle, nint existingToken, uint desiredAccess, OBJECT_ATTRIBUTES* objectAttributes, nint packageSid,
        uint capabilityCount, nint capabilities, uint handleCount, nint handles);

    internal const uint CREATE_SUSPENDED = 0x00000004;
    internal const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    internal const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
    // DETACHED_PROCESS, not CREATE_NO_WINDOW: a console would need a conhost.exe child, which the one-process job limit
    // kills (the guest then dies with 0xC0000142). No console also means no window can ever appear.
    internal const uint DETACHED_PROCESS = 0x00000008;
    internal const uint STARTF_USESTDHANDLES = 0x00000100;
    internal const int PROC_THREAD_ATTRIBUTE_HANDLE_LIST = 0x00020002;
    internal const int PROC_THREAD_ATTRIBUTE_CHILD_PROCESS_POLICY = 0x0002000E;
    internal const uint PROCESS_CREATION_CHILD_PROCESS_RESTRICTED = 0x01;

    private const int JobObjectBasicUIRestrictions = 4;
    internal const int JobObjectExtendedLimitInformation = 9;
    private const int JobObjectCpuRateControlInformation = 15;
    private const uint JOB_OBJECT_LIMIT_ACTIVE_PROCESS = 0x00000008;
    private const uint JOB_OBJECT_LIMIT_PROCESS_MEMORY = 0x00000100;
    private const uint JOB_OBJECT_LIMIT_DIE_ON_UNHANDLED_EXCEPTION = 0x00000400;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;
    private const uint JOB_OBJECT_UILIMIT_ALL = 0x000000FF; // handles, clipboard r/w, system parameters,
    // display settings, global atoms, desktop, exit windows
    private const uint JOB_OBJECT_CPU_RATE_CONTROL_ENABLE = 0x1;
    private const uint JOB_OBJECT_CPU_RATE_CONTROL_HARD_CAP = 0x4;

    private const uint TOKEN_ASSIGN_PRIMARY = 0x0001;
    private const uint TOKEN_DUPLICATE = 0x0002;
    private const uint TOKEN_QUERY = 0x0008;
    private const uint TOKEN_ADJUST_DEFAULT = 0x0080;
    private const uint DISABLE_MAX_PRIVILEGE = 0x1;
    private const int TokenIntegrityLevel = 25;
    private const uint SE_GROUP_INTEGRITY = 0x00000020;
    private const int SE_FILE_OBJECT = 1;
    private const uint LABEL_SECURITY_INFORMATION = 0x00000010;

    [StructLayout(LayoutKind.Sequential)]
    internal struct STARTUPINFOW
    {
        public uint cb;
        public nint lpReserved;
        public nint lpDesktop;
        public nint lpTitle;
        public uint dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public ushort wShowWindow, cbReserved2;
        public nint lpReserved2;
        public nint hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct STARTUPINFOEXW
    {
        public STARTUPINFOW StartupInfo;
        public nint lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PROCESS_INFORMATION
    {
        public nint hProcess, hThread;
        public uint dwProcessId, dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount,
            ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_UI_RESTRICTIONS
    {
        public uint UIRestrictionsClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_CPU_RATE_CONTROL_INFORMATION
    {
        public uint ControlFlags;
        public uint CpuRate;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SID_AND_ATTRIBUTES
    {
        public nint Sid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_MANDATORY_LABEL
    {
        public SID_AND_ATTRIBUTES Label;
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateJobObjectW(nint lpJobAttributes, string? lpName);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial int SetInformationJobObject(nint hJob, int infoClass, void* info, uint length);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static unsafe partial int QueryInformationJobObject(
        nint hJob, int infoClass, void* info, uint length, uint* returnLength);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial int AssignProcessToJobObject(nint hJob, nint hProcess);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial int TerminateJobObject(nint hJob, uint exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial int TerminateProcess(nint hProcess, uint exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static unsafe partial int InitializeProcThreadAttributeList(nint list, int count, int flags, nint* size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static unsafe partial int UpdateProcThreadAttribute(
        nint list, uint flags, nint attribute, void* value, nint size, nint previous, nint returnSize);

    [LibraryImport("kernel32.dll")]
    internal static partial void DeleteProcThreadAttributeList(nint list);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    internal static unsafe partial int CreateProcessAsUserW(
        nint token,
            char* applicationName,
            char* commandLine,
            nint processAttributes,
            nint threadAttributes,
            int inheritHandles,
        uint creationFlags,
            char* environment,
            char* currentDirectory,
            STARTUPINFOEXW* startupInfo,
            PROCESS_INFORMATION* processInformation);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial uint ResumeThread(nint hThread);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial int CloseHandle(nint handle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static unsafe partial int GetExitCodeProcess(nint hProcess, uint* exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial uint WaitForSingleObject(nint handle, uint milliseconds);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial int SetHandleInformation(nint handle, uint mask, uint flags);

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(nint mem);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static unsafe partial int OpenProcessToken(nint process, uint access, nint* token);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static unsafe partial int CreateRestrictedToken(
        nint existing,
            uint flags,
            uint disableSidCount,
            nint sidsToDisable,
            uint deletePrivilegeCount,
            nint privilegesToDelete,
        uint restrictedSidCount, nint sidsToRestrict, nint* newToken);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static unsafe partial int SetTokenInformation(nint token, int infoClass, void* info, uint length);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial int ConvertStringSidToSidW(string sid, nint* psid);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static unsafe partial int ConvertSidToStringSidW(nint sid, nint* str);

    [LibraryImport("advapi32.dll")]
    private static partial uint GetLengthSid(nint sid);

    [LibraryImport("userenv.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial int DeriveAppContainerSidFromAppContainerName(string name, nint* sid);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial int ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string sddl, uint revision, nint* sd, nint size);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static unsafe partial int GetSecurityDescriptorSacl(nint sd, int* present, nint* sacl, int* defaulted);

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint SetNamedSecurityInfoW(
        string name, int objectType, uint securityInfo, nint owner, nint group, nint dacl, nint sacl);
}
