using System.Collections.Concurrent;
using System.Text;
using SIPSorcery.Net;

var lanConfiguration = new RTCConfiguration
{
    // Deliberately empty: the LAN path must not contact STUN or TURN services.
    iceServers = [],
};

using var operatorPeer = new RTCPeerConnection(lanConfiguration);
using var clientPeer = new RTCPeerConnection(lanConfiguration);

var operatorConnected = NewSignal();
var clientConnected = NewSignal();
var reliableMessageReceived = NewSignalOf<string>();
var lossyMessageReceived = NewSignalOf<string>();
var remoteChannelsOpened = NewSignal();
var pendingForOperator = new ConcurrentQueue<RTCIceCandidateInit>();
var pendingForClient = new ConcurrentQueue<RTCIceCandidateInit>();
var operatorRemoteDescriptionSet = false;
var clientRemoteDescriptionSet = false;
var candidateTypes = new ConcurrentBag<RTCIceCandidateType>();
var remoteOpenCount = 0;

operatorPeer.onconnectionstatechange += state =>
{
    Console.WriteLine($"operator connection: {state}");
    if (state == RTCPeerConnectionState.connected) operatorConnected.TrySetResult();
    if (state == RTCPeerConnectionState.failed) operatorConnected.TrySetException(new InvalidOperationException("Operator peer failed."));
};
clientPeer.onconnectionstatechange += state =>
{
    Console.WriteLine($"client connection: {state}");
    if (state == RTCPeerConnectionState.connected) clientConnected.TrySetResult();
    if (state == RTCPeerConnectionState.failed) clientConnected.TrySetException(new InvalidOperationException("Client peer failed."));
};

operatorPeer.onicecandidate += candidate =>
{
    Console.WriteLine($"operator ICE candidate: {candidate.type}");
    candidateTypes.Add(candidate.type);
    var init = ToInit(candidate);
    if (clientRemoteDescriptionSet) clientPeer.addIceCandidate(init);
    else pendingForClient.Enqueue(init);
};
clientPeer.onicecandidate += candidate =>
{
    Console.WriteLine($"client ICE candidate: {candidate.type}");
    candidateTypes.Add(candidate.type);
    var init = ToInit(candidate);
    if (operatorRemoteDescriptionSet) operatorPeer.addIceCandidate(init);
    else pendingForOperator.Enqueue(init);
};

clientPeer.ondatachannel += channel =>
{
    void MarkOpened()
    {
        Console.WriteLine($"remote channel open: {channel.label}");
        if (Interlocked.Increment(ref remoteOpenCount) == 2) remoteChannelsOpened.TrySetResult();
    }
    channel.onopen += MarkOpened;
    channel.onmessage += (_, protocol, payload) =>
    {
        if (protocol is not (DataChannelPayloadProtocols.WebRTC_String or DataChannelPayloadProtocols.WebRTC_String_Empty)) return;
        var message = Encoding.UTF8.GetString(payload);
        if (channel.label == "control") reliableMessageReceived.TrySetResult(message);
        if (channel.label == "pointer") lossyMessageReceived.TrySetResult(message);
    };
    if (channel.IsOpened) MarkOpened();
};

var reliableControl = await operatorPeer.createDataChannel("control", new RTCDataChannelInit
{
    ordered = true,
});
var lossyPointer = await operatorPeer.createDataChannel("pointer", new RTCDataChannelInit
{
    ordered = false,
    maxRetransmits = 0,
});

var offer = operatorPeer.createOffer(null);
await operatorPeer.setLocalDescription(offer);
EnsureDescriptionAccepted(clientPeer.setRemoteDescription(offer), "offer");
clientRemoteDescriptionSet = true;
Flush(pendingForClient, clientPeer);

var answer = clientPeer.createAnswer(null);
await clientPeer.setLocalDescription(answer);
EnsureDescriptionAccepted(operatorPeer.setRemoteDescription(answer), "answer");
operatorRemoteDescriptionSet = true;
Flush(pendingForOperator, operatorPeer);

await Task.WhenAll(operatorConnected.Task, clientConnected.Task, remoteChannelsOpened.Task)
    .WaitAsync(TimeSpan.FromSeconds(20));

reliableControl.send("authorized-control");
lossyPointer.send("fresh-pointer");

var received = await Task.WhenAll(reliableMessageReceived.Task, lossyMessageReceived.Task)
    .WaitAsync(TimeSpan.FromSeconds(10));

if (received[0] != "authorized-control" || received[1] != "fresh-pointer")
{
    throw new InvalidOperationException("Data channel payload mismatch.");
}
if (candidateTypes.IsEmpty || candidateTypes.Any(type => type != RTCIceCandidateType.host))
{
    throw new InvalidOperationException("LAN probe emitted a non-host ICE candidate.");
}
if (reliableControl.ordered != true || lossyPointer.ordered != false || lossyPointer.maxRetransmits != 0)
{
    throw new InvalidOperationException("Data channel reliability profiles were not preserved.");
}

Console.WriteLine($"PASS: two peers connected with {candidateTypes.Count} host-only ICE candidates and two SCTP data-channel profiles.");

static TaskCompletionSource NewSignal() =>
    new(TaskCreationOptions.RunContinuationsAsynchronously);

static TaskCompletionSource<T> NewSignalOf<T>() =>
    new(TaskCreationOptions.RunContinuationsAsynchronously);

static RTCIceCandidateInit ToInit(RTCIceCandidate candidate) => new()
{
    candidate = candidate.candidate,
    sdpMid = candidate.sdpMid,
    sdpMLineIndex = candidate.sdpMLineIndex,
    usernameFragment = candidate.usernameFragment,
};

static void Flush(ConcurrentQueue<RTCIceCandidateInit> candidates, RTCPeerConnection destination)
{
    while (candidates.TryDequeue(out var candidate)) destination.addIceCandidate(candidate);
}

static void EnsureDescriptionAccepted(SetDescriptionResultEnum result, string descriptionType)
{
    if (result != SetDescriptionResultEnum.OK)
    {
        throw new InvalidOperationException($"Remote {descriptionType} was rejected: {result}.");
    }
}
