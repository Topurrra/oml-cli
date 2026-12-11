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
    private static string EnsureContainerSid()
    {
        lock (s_sidLock)
        {
            if (s_containerSidString is not null) return s_containerSidString;
            unsafe
            {
                nint sid;
                var hr = DeriveAppContainerSidFromAppContainerName(ContainerName, &sid);
                if (hr != 0)
                {
                    throw CodemodeException.ConfigError(
                        $"Could not derive the AppContainer SID (HRESULT 0x{hr:X8}).",
                        "AppContainer needs Windows 8 or later; set sandbox.isolation to \"job\" on this machine.");
                }

                nint str;
                if (ConvertSidToStringSidW(sid, &str) == 0)
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                s_containerSidString = Marshal.PtrToStringUni(str)!;
                LocalFree(str);
                s_containerSid = sid; // kept for the life of the process
            }

            return s_containerSidString;
        }
    }

    /// <summary>
    /// Adds an inheritable (OI|CI) allow ACE for the container SID unless one with these rights is already there.
    /// Plain Win32 rather than System.Security.AccessControl: same effect, much less native code in the AOT binary.
    /// SetNamedSecurityInfo propagates the inheritable ACE to existing children.
    /// </summary>
    private static unsafe void EnsureGrant(string dir, uint rights)
    {
        nint dacl, sd;
        var rc = GetNamedSecurityInfoW(dir, SE_FILE_OBJECT, DACL_SECURITY_INFORMATION, null, null, &dacl, null, &sd);
        if (rc != 0) throw new Win32Exception((int)rc);
        try
        {
            if (dacl == 0 || HasAllowAce(dacl, s_containerSid, rights)) return; // a null DACL already allows everything

            var ea = new EXPLICIT_ACCESS_W
            {
                grfAccessPermissions = rights,
                grfAccessMode = GRANT_ACCESS,
                grfInheritance = SUB_CONTAINERS_AND_OBJECTS_INHERIT,
                Trustee = new TRUSTEE_W { TrusteeForm = TRUSTEE_IS_SID, ptstrName = s_containerSid },
            };
            nint newDacl;
            rc = SetEntriesInAclW(1, &ea, dacl, &newDacl);
            if (rc != 0) throw new Win32Exception((int)rc);
            try
            {
                rc = SetNamedSecurityInfoW(dir, SE_FILE_OBJECT, DACL_SECURITY_INFORMATION, 0, 0, newDacl, 0);
                if (rc != 0) throw new Win32Exception((int)rc);
            }
            finally
            {
                LocalFree(newDacl);
            }
        }
        finally
        {
            LocalFree(sd);
        }
    }

    /// <summary>The container SID (derived from the fixed name; nothing is registered).</summary>
    internal static string ContainerSidString() => EnsureContainerSid();

    /// <summary>Adds the inheritable read+execute ACE for the container SID on <paramref name="dir"/> (no-op when
    /// already there).</summary>
    internal static void GrantRead(string dir)
    {
        EnsureContainerSid();
        EnsureGrant(dir, FILE_READ_EXECUTE);
    }

    /// <summary>True when <paramref name="dir"/> carries our inheritable read+execute ACE.</summary>
    internal static unsafe bool HasReadGrant(string dir)
    {
        EnsureContainerSid();
        nint dacl, sd;
        var rc = GetNamedSecurityInfoW(dir, SE_FILE_OBJECT, DACL_SECURITY_INFORMATION, null, null, &dacl, null, &sd);
        if (rc != 0) throw new Win32Exception((int)rc);
        try
        {
            return dacl != 0 && HasAllowAce(dacl, s_containerSid, FILE_READ_EXECUTE);
        }
        finally
        {
            LocalFree(sd);
        }
    }

    /// <summary>
    /// Removes every explicit ACE of the container SID from <paramref name="dir"/> (the SID is ours alone, so these are
    /// exactly the ACEs we added) and lets Windows drop the inherited copies on the children. Returns false when there
    /// was nothing to remove. </summary>
    internal static unsafe bool RevokeAccess(string dir)
    {
        EnsureContainerSid();
        nint dacl, sd;
        var rc = GetNamedSecurityInfoW(dir, SE_FILE_OBJECT, DACL_SECURITY_INFORMATION, null, null, &dacl, null, &sd);
        if (rc != 0) throw new Win32Exception((int)rc);
        try
        {
            if (dacl == 0 || !HasAnyAce(dacl, s_containerSid)) return false;

            var ea = new EXPLICIT_ACCESS_W
            {
                grfAccessPermissions = 0,
                grfAccessMode = REVOKE_ACCESS,
                grfInheritance = 0,
                Trustee = new TRUSTEE_W { TrusteeForm = TRUSTEE_IS_SID, ptstrName = s_containerSid },
            };
            nint newDacl;
            rc = SetEntriesInAclW(1, &ea, dacl, &newDacl);
            if (rc != 0) throw new Win32Exception((int)rc);
            try
            {
                rc = SetNamedSecurityInfoW(dir, SE_FILE_OBJECT, DACL_SECURITY_INFORMATION, 0, 0, newDacl, 0);
                if (rc != 0) throw new Win32Exception((int)rc);
            }
            finally
            {
                LocalFree(newDacl);
            }

            return true;
        }
        finally
        {
            LocalFree(sd);
        }
    }

    private static unsafe bool HasAnyAce(nint acl, nint sid)
    {
        ACL_SIZE_INFORMATION info;
        if (GetAclInformation(acl, &info, (uint)sizeof(ACL_SIZE_INFORMATION), AclSizeInformation) == 0) return false;
        for (uint i = 0; i < info.AceCount; i++)
        {
            nint ace;
            if (GetAce(acl, i, &ace) == 0) continue;
            var header = (ACE_HEADER*)ace;
            if (header->AceType != ACCESS_ALLOWED_ACE_TYPE) continue;
            if ((header->AceFlags & INHERITED_ACE) != 0) continue; // only explicit entries are ours
            if (EqualSid(ace + sizeof(ACE_HEADER) + sizeof(uint), sid) != 0) return true;
        }

        return false;
    }

    private static unsafe bool HasAllowAce(nint acl, nint sid, uint rights)
    {
        ACL_SIZE_INFORMATION info;
        if (GetAclInformation(acl, &info, (uint)sizeof(ACL_SIZE_INFORMATION), AclSizeInformation) == 0) return false;
        for (uint i = 0; i < info.AceCount; i++)
        {
            nint ace;
            if (GetAce(acl, i, &ace) == 0) continue;
            var header = (ACE_HEADER*)ace;
            const byte inheritBoth = OBJECT_INHERIT_ACE | CONTAINER_INHERIT_ACE;
            if (header->AceType != ACCESS_ALLOWED_ACE_TYPE || (header->AceFlags & inheritBoth) != inheritBoth) continue;
            var mask = *(uint*)(ace + sizeof(ACE_HEADER));
            var aceSid = ace + sizeof(ACE_HEADER) + sizeof(uint);
            if ((mask & rights) == rights && EqualSid(aceSid, sid) != 0) return true;
        }

        return false;
    }

    /// <summary>Low mandatory label (no-write-up), so a low-integrity guest can write its scratch folder.</summary>
    private static unsafe void SetLowLabel(string dir)
    {
        nint sd;
        if (ConvertStringSecurityDescriptorToSecurityDescriptorW("S:(ML;OICI;NW;;;LW)", 1, &sd, 0) == 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        try
        {
            int present, defaulted;
            nint sacl;
            if (GetSecurityDescriptorSacl(sd, &present, &sacl, &defaulted) == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            var rc = SetNamedSecurityInfoW(dir, SE_FILE_OBJECT, LABEL_SECURITY_INFORMATION, 0, 0, 0, sacl);
            if (rc != 0) throw new Win32Exception((int)rc);
        }
        finally
        {
            LocalFree(sd);
        }
    }
}
