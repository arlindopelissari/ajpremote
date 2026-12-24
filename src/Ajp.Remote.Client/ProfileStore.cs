using System.IO;
using System.Security.Cryptography;
using Ajp.Remote.Core.Lan;

namespace Ajp.Remote.Client;

/// <summary>
/// Profile file, encrypted with DPAPI for the current Windows user.
/// </summary>
internal sealed class ProfileStore(string directory)
{
    // Keeps the former product name: changing it would make existing profiles unreadable.
    private static readonly byte[] Entropy = "AJP Remote profile v1"u8.ToArray();
    private readonly string _path = Path.Combine(directory, "profile.dat");

    /// <summary>Folders used before the product was renamed, newest first.</summary>
    private readonly string[] _legacyPaths =
    [
        Path.Combine(directory, "..", "DeskLume", "profile.dat"),
        Path.Combine(directory, "..", "AJP Remote", "profile.dat")
    ];

    /// <summary>
    /// Returns null when there is no usable profile. <paramref name="isBlocked"/> means the file exists but could not be
    /// read now: it must not be replaced, because it may hold the ID of this PC.
    /// </summary>
    public LocalProfile? Load(out bool isBlocked)
    {
        isBlocked = false;
        try
        {
            ImportLegacyProfile();
            if (new FileInfo(_path) is not { Exists: true, Length: > 0 })
            {
                return null;
            }

            LocalProfile? profile = null;
            try
            {
                var data = ProtectedData.Unprotect(File.ReadAllBytes(_path), Entropy, DataProtectionScope.CurrentUser);
                profile = LocalProfile.Deserialize(data);
                CryptographicOperations.ZeroMemory(data);
            }
            catch (CryptographicException)
            {
            }

            if (profile is null)
            {
                // Damaged or from another user: set aside, so this PC can keep a new ID.
                File.Move(_path, _path + ".damaged", overwrite: true);
            }

            return profile;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            isBlocked = true;
            return null;
        }
    }

    /// <summary>Keeps the ID after the rename. A failure blocks loading, so no new ID is created by mistake.</summary>
    private void ImportLegacyProfile()
    {
        var legacyPath = File.Exists(_path) ? null : _legacyPaths.FirstOrDefault(File.Exists);
        if (legacyPath is null)
        {
            return;
        }

        // Copied, not moved: an older version still installed keeps working with the same ID.
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = _path + ".tmp";
        File.Copy(legacyPath, temporary, overwrite: true);
        File.Move(temporary, _path);
    }

    public bool TrySave(LocalProfile profile)
    {
        var data = profile.Serialize();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temporary = _path + ".tmp";
            File.WriteAllBytes(temporary, ProtectedData.Protect(data, Entropy, DataProtectionScope.CurrentUser));
            File.Move(temporary, _path, overwrite: true);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException)
        {
            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
        }
    }
}
