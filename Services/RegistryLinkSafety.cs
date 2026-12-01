using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace WindowsAppsUninstaller.Services;

internal static class RegistryLinkSafety
{
    private const int OpenLink = 0x00000008;
    private const int KeyRead = 0x00020019;
    private const int Wow64View32 = 0x0200;
    private const int Wow64View64 = 0x0100;
    private const uint RegistryLink = 6;

    public static RegistryKey? OpenVerifiedPath(string hive, string path, string view)
    {
        var predefined = hive == "HKLM" ? unchecked((int)0x80000002) : unchecked((int)0x80000001);
        using var root = new SafeRegistryHandle(new IntPtr(predefined), ownsHandle: false);
        RegistryKey? current = null;
        try
        {
            foreach (var segment in path.Split('\\'))
            {
                var next = OpenVerifiedChild(current?.Handle ?? root, current?.Name ?? hive, segment, view);
                current?.Dispose();
                current = next;
                if (current is null) return null;
            }
            var result = current;
            current = null;
            return result;
        }
        finally { current?.Dispose(); }
    }

    public static void VerifyDescendants(RegistryKey key, string view)
    {
        foreach (var childName in key.GetSubKeyNames())
        {
            using var child = OpenVerifiedChild(key.Handle, key.Name, childName, view);
            if (child is not null) VerifyDescendants(child, view);
        }
    }

    private static RegistryKey? OpenVerifiedChild(SafeRegistryHandle parent, string parentName, string childName, string view)
    {
        var flags = view == "32-bit" ? Wow64View32 : Wow64View64;
        var code = RegOpenKeyEx(parent, childName, OpenLink, KeyRead | flags, out var handle);
        if (code != 0)
        {
            handle?.Dispose();
            if (code is 2 or 3) return null;
            throw new Win32Exception(code);
        }
        try
        {
            code = RegQueryValueEx(handle, "SymbolicLinkValue", IntPtr.Zero, out var type, IntPtr.Zero, out _);
            if (code == 0 && type == RegistryLink)
                throw new InvalidOperationException($"A registry link blocks deletion: {parentName}\\{childName}");
            if (code is not (0 or 2)) throw new Win32Exception(code);
            return RegistryKey.FromHandle(handle, view == "32-bit" ? RegistryView.Registry32 : RegistryView.Registry64);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    [DllImport("advapi32.dll", EntryPoint = "RegOpenKeyExW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int RegOpenKeyEx(SafeRegistryHandle key, string subKey, int options, int access, out SafeRegistryHandle result);

    [DllImport("advapi32.dll", EntryPoint = "RegQueryValueExW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int RegQueryValueEx(SafeRegistryHandle key, string valueName, IntPtr reserved, out uint type, IntPtr data, out uint byteCount);
}
