using System.Runtime.InteropServices;

namespace Ajp.Remote.Client;

internal static partial class ClientNativeMethods
{
    private const uint InformationSound = 0x40;

    /// <summary>Plays the Windows notification sound chosen by the user; silent if sounds are off.</summary>
    public static void PlayRequestSound() => _ = MessageBeep(InformationSound);

    /// <summary>Shows the Windows sign-in screen. Same as Windows key + L; nothing is closed.</summary>
    public static bool LockThisComputer() => LockWorkStation();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool MessageBeep(uint type);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool LockWorkStation();
}
