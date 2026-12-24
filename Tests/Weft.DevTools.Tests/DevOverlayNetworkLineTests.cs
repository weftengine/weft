using Xunit;

namespace Weft.DevTools.Tests;

public class DevOverlayNetworkLineTests
{
    private static readonly OverlayNetworkPeer Peer = new(2, 45, 0.987f, 2048, 10_240, 612, 30, 3, 0.066f);

    [Fact]
    public void TheLinesOfAServerNameItsClientsTheirTrafficAndWhatWaits()
    {
        var network = new OverlayNetwork(true, 900, 30, 0.1f, [Peer]);
        Assert.Equal("server, 1 connection(s), tick 900 at 30 Hz", DevOverlay.NetworkLine(network));
        Assert.Equal("client 2: ping 45 ms, quality 99%", DevOverlay.NetworkPeerLine(true, Peer));
        Assert.Equal("  in 2.0 KB/s, out 10.0 KB/s", DevOverlay.NetworkTrafficLine(Peer));
        Assert.Equal("  snapshot 612 B, 30 entities, 3 waiting", DevOverlay.NetworkSnapshotLine(network, Peer));
    }

    [Fact]
    public void TheLinesOfAClientNameTheServerAndTheInterpolationBuffer()
    {
        var network = new OverlayNetwork(false, 12, 20, 0.1f, [Peer]);
        OverlayNetworkPeer unknown = Peer with { PingMilliseconds = -1, Quality = -1 };
        Assert.Equal("client, 1 connection(s), tick 12 at 20 Hz", DevOverlay.NetworkLine(network));
        Assert.Equal("server: ping ? ms, quality ?%", DevOverlay.NetworkPeerLine(false, unknown));
        Assert.Equal("  snapshot 612 B, 30 entities, buffer 66 of 100 ms", DevOverlay.NetworkSnapshotLine(network, Peer));
    }
}
