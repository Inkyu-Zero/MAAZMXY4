using MFAAvalonia.Services;

static void Require(bool value, string message)
{
    if (!value) throw new InvalidOperationException(message);
}

var gate = new LiveViewFrameGate();
var oldFrame = gate.Snapshot();
Require(gate.CanDisplay(oldFrame, true, false), "Initial connected frame should display");
gate.Invalidate();
Require(!gate.CanDisplay(oldFrame, true, false), "A queued frame from the previous target must be discarded");
var newFrame = gate.Snapshot();
Require(!gate.CanDisplay(newFrame, false, false), "Disconnected frames must not display");
Require(!gate.CanDisplay(newFrame, true, true), "Connecting frames must not display");
Require(gate.CanDisplay(newFrame, true, false), "The new target can display once connected");
Require(gate.CanClear(newFrame, oldFrame, false), "An old frame should be cleared after changing target");
Require(!gate.CanClear(oldFrame, oldFrame, false), "An obsolete clear must not affect a later target");
Require(!gate.CanClear(newFrame, newFrame, false), "A delayed clear must not erase a newly displayed frame");
Require(!gate.CanClear(newFrame, oldFrame, true), "A disposed view must not process a queued clear");
Require(!LiveViewFrameGate.ShouldPoll(false, false, false), "Collapsed task preview must not capture");
Require(LiveViewFrameGate.ShouldPoll(false, true, false), "The monitor page keeps its independent override");
Require(!LiveViewFrameGate.ShouldPoll(true, true, true), "No preview should capture during connection");
Console.WriteLine("PASS live-view target generations, connection and monitor override");

Require(LiveViewFrameGate.CanReusePreview(true, newFrame, newFrame, false), "Pending capture should not copy an already displayed frame");
Require(!LiveViewFrameGate.CanReusePreview(false, newFrame, newFrame, false), "Always accept completed submissions");
Require(!LiveViewFrameGate.CanReusePreview(true, newFrame, oldFrame, false), "A new target cannot reuse the old target's frame");
Require(!LiveViewFrameGate.CanReusePreview(true, newFrame, newFrame, true), "Missing frame warnings keep their own timeline");
var random = new Random(42);
foreach (int width in Enumerable.Range(1, 64).Concat(new[] { 939, 940, 1147, 1148, 1880 }))
{
    var bgr = new byte[width * 3];
    random.NextBytes(bgr);
    var bgra = Enumerable.Repeat((byte)87, width * 4 + 7).ToArray();
    foreach (var simd in new[] { false, true })
    {
        Array.Fill(bgra, (byte)87);
        LiveViewPixels.Expand(bgr, bgra, allowVector: simd);
        for (int x = 0; x < width; x++)
        {
            Require(bgr.AsSpan(3 * x, 3).SequenceEqual(bgra.AsSpan(4 * x, 3)) && bgra[4 * x + 3] == 255,
                $"BGR row pixel mismatch at {x} of {width} (vector enabled = {simd})");
        }
        Require(bgra.Skip(width * 4).All(b => b == 87), "Destination padding must not be overwritten");
    }
}
Console.WriteLine("PASS preview reuse and BGR pixel equivalence across 69 widths including padded rows and fallback.");
