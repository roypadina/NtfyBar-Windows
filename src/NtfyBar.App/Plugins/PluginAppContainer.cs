using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace NtfyBar.App;

internal static class PluginAppContainer
{
    private const string ProfilePrefix = "NtfyBar.Plugin.";
    private const string Catalog = @"Software\NtfyBar\PluginAppContainers";
    // HRESULT_FROM_WIN32(ERROR_ALREADY_EXISTS)
    private const int AlreadyExists = unchecked((int)0x800700B7);
    private static readonly object Gate = new();

    internal static string Name(string id, string source, bool preview = false)
    {
        var key = id + "\0" + source + (preview ? "\0" + Guid.NewGuid().ToString("N") : "");
        return ProfilePrefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16));
    }

    internal static ProfileSid Open(string name, string packageName)
    {
        lock (Gate)
        {
            // Record the name first so --cleanup can recover it even if launch is interrupted.
            try
            {
                using var catalog = Registry.CurrentUser.CreateSubKey(Catalog);
                if (!Equals(catalog.GetValue(name), packageName)) catalog.SetValue(name, packageName);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                throw new IOException("Couldn't record the plugin's AppContainer profile.", ex);
            }
            var result = CreateAppContainerProfile(name, "NtfyBar Plugin", "Isolated NtfyBar plugin worker",
                IntPtr.Zero, 0, out var sid);
            var operation = nameof(CreateAppContainerProfile);
            if (result == AlreadyExists)
            {
                sid.Dispose();
                result = DeriveAppContainerSidFromAppContainerName(name, out sid);
                operation = nameof(DeriveAppContainerSidFromAppContainerName);
            }
            if (result >= 0 && !sid.IsInvalid) return sid;
            sid.Dispose();
            Check(result, operation);
            throw new IOException($"{operation} didn't return an AppContainer SID.");
        }
    }

    internal static void RemovePackage(string id, string source) => RemoveTracked(Name(id, source));

    /// <summary>A profile that stays behind is empty and still in the catalog: --cleanup removes it.</summary>
    internal static void TryRemovePackage(string id, string source)
    {
        try { RemovePackage(id, source); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException) { }
    }

    internal static void RemoveAll() => RemoveTracked(null);

    internal static void Remove(string name)
    {
        lock (Gate)
        {
            using var catalog = Registry.CurrentUser.OpenSubKey(Catalog, writable: true);
            Delete(name, catalog);
        }
    }

    private static void RemoveTracked(string? packageName)
    {
        lock (Gate)
        {
            using var catalog = Registry.CurrentUser.OpenSubKey(Catalog, writable: true);
            if (catalog is null) return;
            Exception? failure = null;
            foreach (var name in catalog.GetValueNames())
            {
                if (!name.StartsWith(ProfilePrefix, StringComparison.Ordinal) || name.Length != ProfilePrefix.Length + 32
                    || name.AsSpan(ProfilePrefix.Length).ContainsAnyExcept("0123456789ABCDEF")
                    || (packageName is not null && !Equals(catalog.GetValue(name), packageName))) continue;
                try { Delete(name, catalog); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or SecurityException)
                {
                    failure ??= ex;
                }
            }
            if (failure is not null) throw new IOException("Couldn't remove all NtfyBar plugin profiles.", failure);
        }
    }

    private static void Delete(string name, RegistryKey? catalog)
    {
        Check(DeleteAppContainerProfile(name), nameof(DeleteAppContainerProfile));
        catalog?.DeleteValue(name, throwOnMissingValue: false);
    }

    private static void Check(int result, string operation)
    {
        if (result >= 0) return;
        if ((result & 0x7FFF0000) == 0x00070000)
        {
            var error = result & 0xFFFF;
            throw new Win32Exception(error, $"{operation} failed (Windows error {error}).");
        }
        throw new IOException($"{operation} failed (HRESULT 0x{result:X8}).");
    }

    internal sealed class ProfileSid() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
    {
        protected override bool ReleaseHandle() => FreeSid(handle) == IntPtr.Zero;
    }

    [DllImport("userenv.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int CreateAppContainerProfile(string name, string displayName, string description,
        IntPtr capabilities, uint capabilityCount, out ProfileSid sid);

    [DllImport("userenv.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int DeriveAppContainerSidFromAppContainerName(string name, out ProfileSid sid);

    [DllImport("userenv.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int DeleteAppContainerProfile(string name);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern IntPtr FreeSid(IntPtr sid);
}
