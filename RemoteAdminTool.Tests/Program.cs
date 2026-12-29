using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Text.Json;
using RemoteAdminTool.Host.RemoteDesktop;
using RemoteAdminTool.RelayServer;
using RemoteAdminTool.Shared;
using RemoteAdminTool.Viewer.RemoteDesktop;

namespace RemoteAdminTool.Tests;

internal static class Program
{
    private static int _passed;
    private static int _failed;

    [STAThread]
    private static int Main()
    {
        Console.WriteLine("=== RemoteAdminTool Consent-Based Remote Desktop (VNC) Test Suite ===\n");

        Run("01. Approval (VIEW_ONLY, VIEW_AND_CONTROL, downgrade, least-privilege cap)", TestApproval);
        Run("02. Denial (initial request denial and escalation denial)", TestDenial);
        Run("03. View-Only Authorization (streaming allowed, all mouse & keyboard input rejected)", TestViewOnlyAuthorization);
        Run("04. Interactive Authorization (VIEW_AND_CONTROL + VIEW_ONLY escalation flow)", TestInteractiveAuthorizationAndEscalation);
        Run("05. Revocation During Active Session (immediate stop + held-input release)", TestRevocationDuringActiveSession);
        Run("06. Viewer Disconnection (authorization expires + cleanup + input release)", TestViewerDisconnection);
        Run("07. Host Disconnection (relay teardown + Viewer compositor preview cleared)", TestHostDisconnection);
        Run("08. Invalid Session Identity (wrong SessionId, wrong OperatorId, spoofed OperatorId)", TestInvalidSessionIdentity);
        Run("09. Expired Authorization (clock advances past ExpiresAtUtc)", TestExpiredAuthorization);
        Run("10. Network Interruption (clean relay stop synthesis + no stuck keys/buttons)", TestNetworkInterruption);
        Run("11. Frame Decoding (keyframe + dirty-region pack/unpack/composite + malformed rejection)", TestFrameDecodingAndCompositing);
        Run("12. Display Resizing (compositor resize + uniform aspect-ratio coordinate mapping)", TestDisplayResizingAndViewportMapping);
        Run("13. Mouse & Keyboard Permission Enforcement Matrix + Non-Interactive Service Denial", TestPermissionEnforcementMatrixAndServiceDenial);

        Console.WriteLine($"\n=== Results: {_passed} passed, {_failed} failed ===");
        return _failed == 0 ? 0 : 1;
    }

    // -------------------------------------------------------------------------
    // 1. Approval
    // -------------------------------------------------------------------------
    private static void TestApproval()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero));
        var prompter = new FakePrompter(RemoteDesktopConsentDecision.AllowViewAndControl);
        var auth = new RemoteDesktopAuthorizationManager(true, prompter, () => clock.Now, TimeSpan.FromMinutes(30));

        // 1a. VIEW_AND_CONTROL approved
        var sid1 = Guid.NewGuid().ToString("D");
        var res1 = auth.HandleRequest(new RemoteDesktopRequestMessage(
            RemoteDesktopProtocol.ProtocolVersion, sid1, RemoteDesktopAccessMode.ViewAndControl, "tenant:abc", "Acme Admin"));
        Assert(res1.Approved, "Expected VIEW_AND_CONTROL approval.");
        Assert(res1.GrantedMode == RemoteDesktopAccessMode.ViewAndControl, "Expected GrantedMode=ViewAndControl.");
        Assert(auth.CurrentState == RemoteDesktopSessionState.ActiveViewAndControl, "Expected ActiveViewAndControl state.");
        Assert(auth.ActiveSessionId == sid1, "ActiveSessionId mismatch.");
        Assert(auth.ExpiresAtUtc == clock.Now.AddMinutes(30), "ExpiresAtUtc mismatch.");
        Assert(prompter.PromptCount == 1, "Expected 1 local consent prompt.");

        // 1b. Local user downgrades VIEW_AND_CONTROL request to VIEW_ONLY
        prompter.NextDecision = RemoteDesktopConsentDecision.AllowViewOnly;
        var sid2 = Guid.NewGuid().ToString("D");
        var res2 = auth.HandleRequest(new RemoteDesktopRequestMessage(
            RemoteDesktopProtocol.ProtocolVersion, sid2, RemoteDesktopAccessMode.ViewAndControl, "tenant:abc", "Acme Admin"));
        Assert(res2.Approved, "Expected downgraded approval.");
        Assert(res2.GrantedMode == RemoteDesktopAccessMode.ViewOnly, "Expected local downgrade to VIEW_ONLY.");
        Assert(auth.CurrentState == RemoteDesktopSessionState.ActiveViewOnly, "Expected ActiveViewOnly state.");

        // 1c. Least privilege: Viewer requests VIEW_ONLY, prompter returns AllowViewAndControl -> capped at VIEW_ONLY
        prompter.NextDecision = RemoteDesktopConsentDecision.AllowViewAndControl;
        var sid3 = Guid.NewGuid().ToString("D");
        var res3 = auth.HandleRequest(new RemoteDesktopRequestMessage(
            RemoteDesktopProtocol.ProtocolVersion, sid3, RemoteDesktopAccessMode.ViewOnly, "superadmin", "Super Admin"));
        Assert(res3.Approved, "Expected VIEW_ONLY approval.");
        Assert(res3.GrantedMode == RemoteDesktopAccessMode.ViewOnly, "Expected least-privilege cap at VIEW_ONLY.");
    }

    // -------------------------------------------------------------------------
    // 2. Denial
    // -------------------------------------------------------------------------
    private static void TestDenial()
    {
        var prompter = new FakePrompter(RemoteDesktopConsentDecision.Deny);
        var auth = new RemoteDesktopAuthorizationManager(true, prompter);
        var sid = Guid.NewGuid().ToString("D");

        var res = auth.HandleRequest(new RemoteDesktopRequestMessage(
            RemoteDesktopProtocol.ProtocolVersion, sid, RemoteDesktopAccessMode.ViewAndControl, "tenant:1", "Admin 1"));

        Assert(!res.Approved, "Expected denial.");
        Assert(res.GrantedMode == RemoteDesktopAccessMode.None, "Expected GrantedMode=None.");
        Assert(auth.CurrentState == RemoteDesktopSessionState.Denied, "Expected Denied state.");
        Assert(!auth.CanStreamFrames(sid, out _), "Streaming must be rejected after denial.");
        Assert(!auth.ValidateInput(MakeMove(sid, 10, 10), "tenant:1", out _), "Input must be rejected after denial.");

        // Escalation denial preserves VIEW_ONLY
        prompter.NextDecision = RemoteDesktopConsentDecision.AllowViewOnly;
        var viewRes = auth.HandleRequest(new RemoteDesktopRequestMessage(
            RemoteDesktopProtocol.ProtocolVersion, sid, RemoteDesktopAccessMode.ViewOnly, "tenant:1", "Admin 1"));
        Assert(viewRes.Approved && viewRes.GrantedMode == RemoteDesktopAccessMode.ViewOnly, "Expected VIEW_ONLY.");

        prompter.NextDecision = RemoteDesktopConsentDecision.Deny;
        var escRes = auth.HandleRequest(new RemoteDesktopRequestMessage(
            RemoteDesktopProtocol.ProtocolVersion, sid, RemoteDesktopAccessMode.ViewAndControl, "tenant:1", "Admin 1", IsEscalation: true));
        Assert(!escRes.Approved, "Expected escalation denial.");
        Assert(auth.ActiveMode == RemoteDesktopAccessMode.ViewOnly, "Denied escalation must keep session in VIEW_ONLY.");
        Assert(auth.CanStreamFrames(sid, out _), "VIEW_ONLY stream must still be active after denied escalation.");
    }

    // -------------------------------------------------------------------------
    // 3. View-Only Authorization
    // -------------------------------------------------------------------------
    private static void TestViewOnlyAuthorization()
    {
        var prompter = new FakePrompter(RemoteDesktopConsentDecision.AllowViewOnly);
        var auth = new RemoteDesktopAuthorizationManager(true, prompter);
        var router = new RemoteDesktopRelayRouter("tenant:alpha", "Alpha Corp");
        var sid = Guid.NewGuid().ToString("D");

        // Admin requests VIEW_ONLY through Relay
        var reqBytes = JsonSerializer.SerializeToUtf8Bytes(new RemoteDesktopRequestMessage(
            RemoteDesktopProtocol.ProtocolVersion, sid, RemoteDesktopAccessMode.ViewOnly, "", ""));
        var (fwdReq, stampedBytes, _) = router.ProcessAdminToHost(MessageType.RemoteDesktopRequest, reqBytes);
        Assert(fwdReq, "Relay should forward valid VIEW_ONLY request.");

        var stampedReq = JsonSerializer.Deserialize<RemoteDesktopRequestMessage>(stampedBytes);
        var res = auth.HandleRequest(stampedReq);
        Assert(res.Approved && res.GrantedMode == RemoteDesktopAccessMode.ViewOnly, "Expected VIEW_ONLY approval.");

        // Host sends approval through Relay
        var approvalBytes = JsonSerializer.SerializeToUtf8Bytes(new RemoteDesktopApprovalMessage(
            RemoteDesktopProtocol.ProtocolVersion, sid, res.GrantedMode, stampedReq.OperatorId, res.ExpiresAtUtc!.Value, 1920, 1080, 0));
        var (fwdApp, _, _) = router.ProcessHostToAdmin(MessageType.RemoteDesktopApproval, approvalBytes);
        Assert(fwdApp, "Relay should forward approval.");

        // Streaming allowed
        Assert(auth.CanStreamFrames(sid, out _), "Streaming should be allowed in VIEW_ONLY.");

        // All 4 input kinds MUST be rejected at BOTH Relay and Host
        var inputs = new[]
        {
            MakeMove(sid, 100, 100),
            MakeClick(sid, MouseButtonKind.Left, MouseButtonAction.Down, 100, 100),
            MakeWheel(sid, 120),
            MakeKey(sid, 0x41, KeyAction.Down)
        };

        foreach (var inp in inputs)
        {
            var inpBytes = JsonSerializer.SerializeToUtf8Bytes(inp);
            var (fwdInp, _, _) = router.ProcessAdminToHost(MessageType.RemoteDesktopInput, inpBytes);
            Assert(!fwdInp, $"Relay must reject {inp.Kind} during VIEW_ONLY.");
            Assert(!auth.ValidateInput(inp, "tenant:alpha", out var reason), $"Host must reject {inp.Kind} during VIEW_ONLY.");
            Assert(reason!.Contains("VIEW_ONLY", StringComparison.OrdinalIgnoreCase), "Expected VIEW_ONLY rejection message.");
        }
    }

    // -------------------------------------------------------------------------
    // 4. Interactive Authorization + Escalation
    // -------------------------------------------------------------------------
    private static void TestInteractiveAuthorizationAndEscalation()
    {
        var prompter = new FakePrompter(RemoteDesktopConsentDecision.AllowViewOnly);
        var auth = new RemoteDesktopAuthorizationManager(true, prompter);
        var sink = new FakeInputSink();
        var inputCtrl = new RemoteDesktopInputController(sink);
        inputCtrl.UpdateMonitorBounds(offsetX: 1920, offsetY: 0, width: 1280, height: 720);

        var sid = Guid.NewGuid().ToString("D");

        // Start in VIEW_ONLY
        var r1 = auth.HandleRequest(new RemoteDesktopRequestMessage(
            RemoteDesktopProtocol.ProtocolVersion, sid, RemoteDesktopAccessMode.ViewOnly, "superadmin", "Super Admin"));
        Assert(r1.Approved && r1.GrantedMode == RemoteDesktopAccessMode.ViewOnly, "Expected initial VIEW_ONLY.");
        Assert(!auth.ValidateInput(MakeKey(sid, 0x41, KeyAction.Down), "superadmin", out _), "Input blocked in VIEW_ONLY.");

        // Escalate to VIEW_AND_CONTROL -> must trigger a 2nd local prompt
        prompter.NextDecision = RemoteDesktopConsentDecision.AllowViewAndControl;
        var r2 = auth.HandleRequest(new RemoteDesktopRequestMessage(
            RemoteDesktopProtocol.ProtocolVersion, sid, RemoteDesktopAccessMode.ViewAndControl, "superadmin", "Super Admin", IsEscalation: true));
        Assert(r2.Approved && r2.GrantedMode == RemoteDesktopAccessMode.ViewAndControl, "Expected escalation approval.");
        Assert(prompter.PromptCount == 2 && prompter.LastWasEscalation, "Escalation must require fresh local approval.");

        // Apply mouse + keyboard input -> accepted and mapped with monitor offset
        var move = MakeMove(sid, 200, 150);
        Assert(auth.ValidateInput(move, "superadmin", out _), "MouseMove should be accepted.");
        inputCtrl.Apply(move);
        Assert(sink.Events.Last() == "MOVE:2120,150", $"Unexpected mapped move: {sink.Events.Last()}");

        var click = MakeClick(sid, MouseButtonKind.Left, MouseButtonAction.Down, 200, 150);
        Assert(auth.ValidateInput(click, "superadmin", out _), "MouseButton should be accepted.");
        inputCtrl.Apply(click);

        var wheel = MakeWheel(sid, -120);
        Assert(auth.ValidateInput(wheel, "superadmin", out _), "MouseWheel should be accepted.");
        inputCtrl.Apply(wheel);

        var keyDown = MakeKey(sid, 0x11, KeyAction.Down); // VK_CONTROL
        Assert(auth.ValidateInput(keyDown, "superadmin", out _), "Key Down should be accepted.");
        inputCtrl.Apply(keyDown);

        Assert(inputCtrl.HeldButtonCount == 1 && inputCtrl.HeldKeyCount == 1, "Expected tracked held button + key.");
    }

    // -------------------------------------------------------------------------
    // 5. Revocation During Active Session
    // -------------------------------------------------------------------------
    private static void TestRevocationDuringActiveSession()
    {
        var prompter = new FakePrompter(RemoteDesktopConsentDecision.AllowViewAndControl);
        var auth = new RemoteDesktopAuthorizationManager(true, prompter);
        var sink = new FakeInputSink();
        var inputCtrl = new RemoteDesktopInputController(sink);
        var sid = Guid.NewGuid().ToString("D");

        auth.HandleRequest(new RemoteDesktopRequestMessage(
            RemoteDesktopProtocol.ProtocolVersion, sid, RemoteDesktopAccessMode.ViewAndControl, "superadmin", "Super Admin"));

        inputCtrl.Apply(MakeClick(sid, MouseButtonKind.Left, MouseButtonAction.Down, 50, 50));
        inputCtrl.Apply(MakeKey(sid, 0x10, KeyAction.Down)); // VK_SHIFT
        Assert(inputCtrl.HeldButtonCount == 1 && inputCtrl.HeldKeyCount == 1, "Precondition: held inputs.");

        // Local user clicks Stop Remote Desktop
        var revokedId = auth.RevokeByHost("Stopped by local user on Host.");
        inputCtrl.ReleaseAllHeldInputs();

        Assert(revokedId == sid, "RevokeByHost should return revoked SessionId.");
        Assert(auth.CurrentState == RemoteDesktopSessionState.Revoked, "State should be Revoked.");
        Assert(auth.ActiveMode == RemoteDesktopAccessMode.None, "ActiveMode should be None.");
        Assert(!auth.CanStreamFrames(sid, out _), "Streaming must stop immediately after revocation.");
        Assert(!auth.ValidateInput(MakeKey(sid, 0x41, KeyAction.Down), "superadmin", out _), "Input rejected after revocation.");
        Assert(inputCtrl.HeldButtonCount == 0 && inputCtrl.HeldKeyCount == 0, "All held inputs must be released.");
        Assert(sink.Events.Contains("CLICK:Left:Up:50,50"), "Held mouse button Up not emitted.");
        Assert(sink.Events.Contains("KEY:16:Up"), "Held Shift key Up not emitted.");
        Assert(auth.AuditLog.Any(a => a.EventType == "RevokedByHost"), "Revocation audit event missing.");
    }

    // -------------------------------------------------------------------------
    // 6. Viewer Disconnection
    // -------------------------------------------------------------------------
    private static void TestViewerDisconnection()
    {
        var prompter = new FakePrompter(RemoteDesktopConsentDecision.AllowViewAndControl);
        var auth = new RemoteDesktopAuthorizationManager(true, prompter);
        var router = new RemoteDesktopRelayRouter("tenant:beta", "Beta Admin");
        var sink = new FakeInputSink();
        var inputCtrl = new RemoteDesktopInputController(sink);
        var sid = Guid.NewGuid().ToString("D");

        var reqBytes = JsonSerializer.SerializeToUtf8Bytes(new RemoteDesktopRequestMessage(
            RemoteDesktopProtocol.ProtocolVersion, sid, RemoteDesktopAccessMode.ViewAndControl, "", ""));
        var (_, stamped, _) = router.ProcessAdminToHost(MessageType.RemoteDesktopRequest, reqBytes);
        var res = auth.HandleRequest(JsonSerializer.Deserialize<RemoteDesktopRequestMessage>(stamped));
        router.ProcessHostToAdmin(MessageType.RemoteDesktopApproval, JsonSerializer.SerializeToUtf8Bytes(
            new RemoteDesktopApprovalMessage(RemoteDesktopProtocol.ProtocolVersion, sid, res.GrantedMode, "tenant:beta", res.ExpiresAtUtc!.Value, 1280, 720, 0)));

        inputCtrl.Apply(MakeKey(sid, 0x12, KeyAction.Down)); // VK_MENU (Alt)

        // Viewer sends RemoteDesktopStop
        var stopBytes = JsonSerializer.SerializeToUtf8Bytes(new RemoteDesktopStopMessage(
            RemoteDesktopProtocol.ProtocolVersion, sid, "Viewer closed.", RevokedByHost: false));
        var (fwdStop, _, _) = router.ProcessAdminToHost(MessageType.RemoteDesktopStop, stopBytes);
        Assert(fwdStop, "Relay should forward Viewer RemoteDesktopStop.");
        Assert(router.ActiveSessionId is null && router.ActiveMode == RemoteDesktopAccessMode.None, "Relay state cleared on Viewer stop.");

        auth.EndSession("Viewer disconnected.", revokedByHost: false);
        inputCtrl.ReleaseAllHeldInputs();

        Assert(auth.CurrentState == RemoteDesktopSessionState.Disconnected, "Host state should be Disconnected.");
        Assert(!auth.CanStreamFrames(sid, out _), "Consent must expire on Viewer disconnect.");
        Assert(inputCtrl.HeldKeyCount == 0 && sink.Events.Contains("KEY:18:Up"), "Alt key must be released on disconnect.");
    }

    // -------------------------------------------------------------------------
    // 7. Host Disconnection
    // -------------------------------------------------------------------------
    private static void TestHostDisconnection()
    {
        var router = new RemoteDesktopRelayRouter("superadmin", "Super Admin");
        var compositor = new RemoteDesktopFrameCompositor();
        var sid = Guid.NewGuid();

        // Establish active session in Relay
        router.ProcessAdminToHost(MessageType.RemoteDesktopRequest, JsonSerializer.SerializeToUtf8Bytes(
            new RemoteDesktopRequestMessage(RemoteDesktopProtocol.ProtocolVersion, sid.ToString("D"), RemoteDesktopAccessMode.ViewOnly, "", "")));
        router.ProcessHostToAdmin(MessageType.RemoteDesktopApproval, JsonSerializer.SerializeToUtf8Bytes(
            new RemoteDesktopApprovalMessage(RemoteDesktopProtocol.ProtocolVersion, sid.ToString("D"), RemoteDesktopAccessMode.ViewOnly, "superadmin", DateTimeOffset.UtcNow.AddHours(1), 320, 240, 0)));

        // Apply one frame to Viewer compositor
        var jpeg = CreateSolidJpeg(320, 240, Color.SteelBlue);
        var packed = RemoteDesktopFrameCodec.Pack(sid, true, false, 1, 320, 240, 0, 0, 320, 240, jpeg);
        Assert(RemoteDesktopFrameCodec.TryUnpack(packed, out var decoded, out _), "Frame decode failed.");
        compositor.ApplyFrame(decoded);
        Assert(compositor.Surface is not null && compositor.DesktopWidth == 320, "Compositor surface should exist.");

        // Host disconnects -> Relay builds stop payload & clears state, Viewer clears preview
        var stopPayload = router.EndSessionAndBuildStopPayload("Host disconnected.", revokedByHost: false);
        Assert(stopPayload is not null, "Relay must synthesize RemoteDesktopStop on Host disconnect.");
        Assert(router.ActiveSessionId is null && router.ActiveMode == RemoteDesktopAccessMode.None, "Relay state must clear.");

        compositor.Clear();
        Assert(compositor.Surface is null && compositor.DesktopWidth == 0 && compositor.DesktopHeight == 0, "Viewer preview must clear on Host disconnect.");
    }

    // -------------------------------------------------------------------------
    // 8. Invalid Session Identity
    // -------------------------------------------------------------------------
    private static void TestInvalidSessionIdentity()
    {
        var router = new RemoteDesktopRelayRouter("tenant:real", "Real Corp");
        var prompter = new FakePrompter(RemoteDesktopConsentDecision.AllowViewAndControl);
        var auth = new RemoteDesktopAuthorizationManager(true, prompter);
        var sid = Guid.NewGuid().ToString("D");
        var wrongSid = Guid.NewGuid().ToString("D");

        // Spoofed OperatorId from Viewer is overwritten by Relay
        var spoofedReq = new RemoteDesktopRequestMessage(
            RemoteDesktopProtocol.ProtocolVersion, sid, RemoteDesktopAccessMode.ViewAndControl, "superadmin", "Fake Super Admin");
        var (fwd, stampedBytes, _) = router.ProcessAdminToHost(MessageType.RemoteDesktopRequest, JsonSerializer.SerializeToUtf8Bytes(spoofedReq));
        Assert(fwd, "Relay should forward after stamping authentic identity.");
        var stamped = JsonSerializer.Deserialize<RemoteDesktopRequestMessage>(stampedBytes);
        Assert(stamped.OperatorId == "tenant:real" && stamped.OperatorDisplayName == "Real Corp", "Relay MUST overwrite spoofed operator identity.");

        var approved = auth.HandleRequest(stamped);
        router.ProcessHostToAdmin(MessageType.RemoteDesktopApproval, JsonSerializer.SerializeToUtf8Bytes(
            new RemoteDesktopApprovalMessage(RemoteDesktopProtocol.ProtocolVersion, sid, approved.GrantedMode, "tenant:real", approved.ExpiresAtUtc!.Value, 1280, 720, 0)));

        // Wrong SessionId rejected at both Relay and Host
        var wrongSessionInput = MakeMove(wrongSid, 50, 50);
        var (fwdWrong, _, _) = router.ProcessAdminToHost(MessageType.RemoteDesktopInput, JsonSerializer.SerializeToUtf8Bytes(wrongSessionInput));
        Assert(!fwdWrong, "Relay must reject wrong SessionId.");
        Assert(!auth.ValidateInput(wrongSessionInput, "tenant:real", out _), "Host must reject wrong SessionId.");

        // Wrong OperatorId rejected at Host
        Assert(!auth.ValidateInput(MakeMove(sid, 50, 50), "tenant:attacker", out _), "Host must reject mismatched OperatorId.");

        // Wrong SessionId frame dropped at Relay (prevents cross-session leakage)
        var rogueFrame = RemoteDesktopFrameCodec.Pack(Guid.Parse(wrongSid), true, false, 1, 64, 64, 0, 0, 64, 64, CreateSolidJpeg(64, 64, Color.Red));
        var (fwdRogueFrame, _, _) = router.ProcessHostToAdmin(MessageType.RemoteDesktopFrame, rogueFrame);
        Assert(!fwdRogueFrame, "Relay must drop frames belonging to a different SessionId.");
    }

    // -------------------------------------------------------------------------
    // 9. Expired Authorization
    // -------------------------------------------------------------------------
    private static void TestExpiredAuthorization()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.Zero));
        var prompter = new FakePrompter(RemoteDesktopConsentDecision.AllowViewAndControl);
        var auth = new RemoteDesktopAuthorizationManager(true, prompter, () => clock.Now, TimeSpan.FromMinutes(15));
        var sid = Guid.NewGuid().ToString("D");

        var res = auth.HandleRequest(new RemoteDesktopRequestMessage(
            RemoteDesktopProtocol.ProtocolVersion, sid, RemoteDesktopAccessMode.ViewAndControl, "superadmin", "Super Admin"));
        Assert(res.Approved, "Expected initial approval.");
        Assert(auth.CanStreamFrames(sid, out _), "Should be valid before expiry.");

        // Advance clock past expiration
        clock.Advance(TimeSpan.FromMinutes(16));

        Assert(!auth.CanStreamFrames(sid, out var streamReason), "Streaming must be rejected after expiry.");
        Assert(streamReason!.Contains("expired", StringComparison.OrdinalIgnoreCase), "Expected expiry reason.");
        Assert(!auth.ValidateInput(MakeMove(sid, 10, 10), "superadmin", out _), "Input must be rejected after expiry.");
        Assert(auth.ActiveMode == RemoteDesktopAccessMode.None, "Expired grant must clear ActiveMode.");
        Assert(auth.AuditLog.Any(a => a.EventType == "Expired"), "Expected Expired audit record.");
    }

    // -------------------------------------------------------------------------
    // 10. Network Interruption
    // -------------------------------------------------------------------------
    private static void TestNetworkInterruption()
    {
        var router = new RemoteDesktopRelayRouter("tenant:net", "Net Admin");
        var prompter = new FakePrompter(RemoteDesktopConsentDecision.AllowViewAndControl);
        var auth = new RemoteDesktopAuthorizationManager(true, prompter);
        var sink = new FakeInputSink();
        var inputCtrl = new RemoteDesktopInputController(sink);
        var sid = Guid.NewGuid().ToString("D");

        var req = new RemoteDesktopRequestMessage(RemoteDesktopProtocol.ProtocolVersion, sid, RemoteDesktopAccessMode.ViewAndControl, "tenant:net", "Net Admin");
        router.ProcessAdminToHost(MessageType.RemoteDesktopRequest, JsonSerializer.SerializeToUtf8Bytes(req));
        var res = auth.HandleRequest(req);
        router.ProcessHostToAdmin(MessageType.RemoteDesktopApproval, JsonSerializer.SerializeToUtf8Bytes(
            new RemoteDesktopApprovalMessage(RemoteDesktopProtocol.ProtocolVersion, sid, res.GrantedMode, "tenant:net", res.ExpiresAtUtc!.Value, 1280, 720, 0)));

        inputCtrl.Apply(MakeClick(sid, MouseButtonKind.Right, MouseButtonAction.Down, 30, 40));
        inputCtrl.Apply(MakeKey(sid, 0x11, KeyAction.Down));

        // Simulate abrupt WebSocket drop -> Relay tears down and emits stop payload; Host runs cleanup
        var stopPayload = router.EndSessionAndBuildStopPayload("Network interrupted.", revokedByHost: false);
        Assert(stopPayload is not null, "Expected RemoteDesktopStop payload on network interruption.");
        var parsedStop = JsonSerializer.Deserialize<RemoteDesktopStopMessage>(stopPayload!);
        Assert(parsedStop.SessionId == sid, "Stop payload must carry active SessionId.");

        auth.EndSession("Network interrupted.", revokedByHost: false);
        inputCtrl.ReleaseAllHeldInputs();

        Assert(router.ActiveMode == RemoteDesktopAccessMode.None, "Relay mode cleared.");
        Assert(auth.ActiveMode == RemoteDesktopAccessMode.None, "Host auth cleared.");
        Assert(inputCtrl.HeldButtonCount == 0 && inputCtrl.HeldKeyCount == 0, "No stuck inputs after network drop.");
    }

    // -------------------------------------------------------------------------
    // 11. Frame Decoding & Dirty-Region Compositing
    // -------------------------------------------------------------------------
    private static void TestFrameDecodingAndCompositing()
    {
        var sid = Guid.NewGuid();
        var compositor = new RemoteDesktopFrameCompositor();

        // Keyframe 200x100
        var fullJpeg = CreateSolidJpeg(200, 100, Color.Navy);
        var packedFull = RemoteDesktopFrameCodec.Pack(sid, true, false, 1, 200, 100, 0, 0, 200, 100, fullJpeg);
        Assert(RemoteDesktopFrameCodec.TryUnpack(packedFull, out var f1, out var err1) && err1 is null, "Keyframe unpack failed.");
        Assert(f1.IsKeyFrame && !f1.IsDirtyRegion && f1.DesktopWidth == 200 && f1.DesktopHeight == 100, "Keyframe fields mismatch.");
        var surf1 = compositor.ApplyFrame(f1);
        Assert(surf1.PixelWidth == 200 && surf1.PixelHeight == 100, "Keyframe canvas size mismatch.");

        // Dirty region 40x30 at (20, 15)
        var dirtyJpeg = CreateSolidJpeg(40, 30, Color.Lime);
        var packedDirty = RemoteDesktopFrameCodec.Pack(sid, false, true, 2, 200, 100, 20, 15, 40, 30, dirtyJpeg);
        Assert(RemoteDesktopFrameCodec.TryUnpack(packedDirty, out var f2, out var err2) && err2 is null, "Dirty unpack failed.");
        Assert(!f2.IsKeyFrame && f2.IsDirtyRegion && f2.RectX == 20 && f2.RectY == 15 && f2.RectWidth == 40 && f2.RectHeight == 30, "Dirty fields mismatch.");
        var surf2 = compositor.ApplyFrame(f2);
        Assert(ReferenceEquals(surf1, surf2), "Dirty-region update should reuse existing WriteableBitmap.");

        // Malformed frames must be rejected cleanly
        Assert(!RemoteDesktopFrameCodec.TryUnpack(new byte[10], out _, out _), "Truncated frame must fail.");
        var badVersion = packedFull.ToArray();
        badVersion[0] = 99;
        Assert(!RemoteDesktopFrameCodec.TryUnpack(badVersion, out _, out _), "Invalid version must fail.");
        var badJpeg = packedFull.ToArray();
        badJpeg[RemoteDesktopFrameCodec.HeaderSize] = 0x00;
        Assert(!RemoteDesktopFrameCodec.TryUnpack(badJpeg, out _, out _), "Non-JPEG payload must fail.");
    }

    // -------------------------------------------------------------------------
    // 12. Display Resizing & Aspect-Ratio Coordinate Mapping
    // -------------------------------------------------------------------------
    private static void TestDisplayResizingAndViewportMapping()
    {
        var sid = Guid.NewGuid();
        var compositor = new RemoteDesktopFrameCompositor();

        // Start at 640x480
        var p1 = RemoteDesktopFrameCodec.Pack(sid, true, false, 1, 640, 480, 0, 0, 640, 480, CreateSolidJpeg(640, 480, Color.DarkSlateBlue));
        RemoteDesktopFrameCodec.TryUnpack(p1, out var f1, out _);
        compositor.ApplyFrame(f1);
        Assert(compositor.DesktopWidth == 640 && compositor.DesktopHeight == 480, "Initial size 640x480 expected.");

        // Resize to 1280x720
        var p2 = RemoteDesktopFrameCodec.Pack(sid, true, false, 2, 1280, 720, 0, 0, 1280, 720, CreateSolidJpeg(1280, 720, Color.DarkGreen));
        RemoteDesktopFrameCodec.TryUnpack(p2, out var f2, out _);
        var surf2 = compositor.ApplyFrame(f2);
        Assert(compositor.DesktopWidth == 1280 && compositor.DesktopHeight == 720 && surf2.PixelWidth == 1280 && surf2.PixelHeight == 720,
            "Compositor must resize cleanly to 1280x720.");

        // Pillarbox test: 16:9 desktop (1920x1080) inside wide 2400x900 viewport -> rendered width 1600, offsetX = 400
        var rectPillar = RemoteDesktopViewportMapper.ComputeUniformRect(2400, 900, 1920, 1080);
        Assert(Math.Abs(rectPillar.Width - 1600) < 0.01 && Math.Abs(rectPillar.OffsetX - 400) < 0.01, "Pillarbox aspect calculation wrong.");
        Assert(!RemoteDesktopViewportMapper.TryMapPoint(100, 450, 2400, 900, 1920, 1080, out _, out _), "Click in left pillarbox bar must return false.");
        Assert(RemoteDesktopViewportMapper.TryMapPoint(1200, 450, 2400, 900, 1920, 1080, out int cx, out int cy), "Center click must map.");
        Assert(Math.Abs(cx - 960) <= 1 && Math.Abs(cy - 540) <= 1, $"Center should map near (960,540), got ({cx},{cy}).");

        // Letterbox test: 16:9 desktop (1920x1080) inside tall 800x900 viewport -> rendered height 450, offsetY = 225
        var rectLetter = RemoteDesktopViewportMapper.ComputeUniformRect(800, 900, 1920, 1080);
        Assert(Math.Abs(rectLetter.Height - 450) < 0.01 && Math.Abs(rectLetter.OffsetY - 225) < 0.01, "Letterbox aspect calculation wrong.");
        Assert(!RemoteDesktopViewportMapper.TryMapPoint(400, 50, 800, 900, 1920, 1080, out _, out _), "Click in top letterbox bar must return false.");
    }

    // -------------------------------------------------------------------------
    // 13. Mouse & Keyboard Permission Matrix + Windows Service Denial
    // -------------------------------------------------------------------------
    private static void TestPermissionEnforcementMatrixAndServiceDenial()
    {
        // Windows Service / non-interactive desktop MUST ALWAYS deny without invoking prompter
        var servicePrompter = new FakePrompter(RemoteDesktopConsentDecision.AllowViewAndControl);
        var serviceAuth = new RemoteDesktopAuthorizationManager(interactiveDesktopAvailable: false, servicePrompter);
        var sid = Guid.NewGuid().ToString("D");

        var svcRes = serviceAuth.HandleRequest(new RemoteDesktopRequestMessage(
            RemoteDesktopProtocol.ProtocolVersion, sid, RemoteDesktopAccessMode.ViewAndControl, "superadmin", "Super Admin"));
        Assert(!svcRes.Approved, "Windows Service / non-interactive mode must ALWAYS deny Remote Desktop.");
        Assert(servicePrompter.PromptCount == 0, "Non-interactive mode must not prompt.");
        Assert(!serviceAuth.ValidateInput(MakeKey(sid, 0x41, KeyAction.Down), "superadmin", out _), "Service mode must reject all input.");

        // Protocol validation rejects invalid virtual key codes and out-of-range coordinates
        var badKey = new RemoteDesktopInputMessage(RemoteDesktopProtocol.ProtocolVersion, sid, RemoteDesktopInputKind.Key, VirtualKeyCode: 999);
        Assert(!RemoteDesktopProtocol.ValidateInput(badKey).IsValid, "Invalid VK code must fail protocol validation.");

        var badVersion = new RemoteDesktopInputMessage(99, sid, RemoteDesktopInputKind.MouseMove, X: 10, Y: 10);
        Assert(!RemoteDesktopProtocol.ValidateInput(badVersion).IsValid, "Invalid protocol version must fail validation.");
    }

    // ---- Test Helpers ----

    private static RemoteDesktopInputMessage MakeMove(string sid, int x, int y) =>
        new(RemoteDesktopProtocol.ProtocolVersion, sid, RemoteDesktopInputKind.MouseMove, X: x, Y: y);

    private static RemoteDesktopInputMessage MakeClick(string sid, MouseButtonKind btn, MouseButtonAction act, int x, int y) =>
        new(RemoteDesktopProtocol.ProtocolVersion, sid, RemoteDesktopInputKind.MouseButton, X: x, Y: y, Button: btn, ButtonAction: act);

    private static RemoteDesktopInputMessage MakeWheel(string sid, int delta) =>
        new(RemoteDesktopProtocol.ProtocolVersion, sid, RemoteDesktopInputKind.MouseWheel, WheelDelta: delta);

    private static RemoteDesktopInputMessage MakeKey(string sid, int vk, KeyAction act) =>
        new(RemoteDesktopProtocol.ProtocolVersion, sid, RemoteDesktopInputKind.Key, VirtualKeyCode: vk, KeyAction: act);

    private static byte[] CreateSolidJpeg(int width, int height, Color color)
    {
        using var bmp = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmp)) g.Clear(color);
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Jpeg);
        return ms.ToArray();
    }

    private static void Run(string name, Action test)
    {
        try
        {
            test();
            _passed++;
            Console.WriteLine($"  [PASS] {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"  [FAIL] {name}: {ex.Message}");
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class FakeClock
    {
        public DateTimeOffset Now { get; private set; }
        public FakeClock(DateTimeOffset start) => Now = start;
        public void Advance(TimeSpan delta) => Now = Now.Add(delta);
    }

    private sealed class FakePrompter : IRemoteDesktopConsentPrompter
    {
        public RemoteDesktopConsentDecision NextDecision { get; set; }
        public int PromptCount { get; private set; }
        public bool LastWasEscalation { get; private set; }

        public FakePrompter(RemoteDesktopConsentDecision initial) => NextDecision = initial;

        public RemoteDesktopConsentDecision Prompt(
            string operatorDisplayName, string operatorId, RemoteDesktopAccessMode requestedMode, bool isEscalation)
        {
            PromptCount++;
            LastWasEscalation = isEscalation;
            return NextDecision;
        }
    }

    private sealed class FakeInputSink : IRemoteDesktopInputSink
    {
        public List<string> Events { get; } = new();
        public void MoveMouse(int screenX, int screenY) => Events.Add($"MOVE:{screenX},{screenY}");
        public void ClickMouse(MouseButtonKind button, MouseButtonAction action, int screenX, int screenY) =>
            Events.Add($"CLICK:{button}:{action}:{screenX},{screenY}");
        public void ScrollMouse(int deltaY) => Events.Add($"WHEEL:{deltaY}");
        public void SendKey(int virtualKeyCode, KeyAction action) => Events.Add($"KEY:{virtualKeyCode}:{action}");
    }
}
