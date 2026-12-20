using System.Runtime.CompilerServices;
using SIPSorcery.Net;

namespace Ajp.Remote.Transport.WebRtc;

/// <summary>
/// SIPSorcery 10.0.17 sends at most 4 SCTP packets every 50 ms and starts with a 4380-byte congestion window that
/// practically never grows (upstream issue #1088). Neither has a public setting, and together they limit screen frames to
/// about 200 KB/s even on loopback. This removes the fixed pause, so the window alone paces the sender, and keeps a floor
/// under that window. On the internet the floor is only the standard initial
/// window (RFC 6928), so congestion control still applies. See ADR 0003; remove it with the
/// H.264 media track. If a library update changes these internals, its default behavior stays in use.
/// </summary>
internal static class SctpSendWindow
{
    internal const uint LanFloorBytes = 64 * 1024;
    internal const uint InternetFloorBytes = 14_600;

    /// <summary>False when the association is not ready or the library internals are not the expected ones.</summary>
    public static bool TryTune(RTCPeerConnection peer, uint floorBytes)
    {
        try
        {
            if (peer.sctp?.RTCSctpAssociation is not { } association || DataSender(association) is not { } sender)
            {
                return false;
            }

            BurstPeriodMilliseconds(sender) = 0;
            ref var window = ref CongestionWindow(sender);
            if (window < floorBytes)
            {
                window = floorBytes;
            }

            return true;
        }
        catch (MissingFieldException)
        {
            return false;
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_dataSender")]
    private static extern ref SctpDataSender? DataSender(SctpAssociation association);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_congestionWindow")]
    private static extern ref uint CongestionWindow(SctpDataSender sender);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_burstPeriodMilliseconds")]
    private static extern ref int BurstPeriodMilliseconds(SctpDataSender sender);
}
