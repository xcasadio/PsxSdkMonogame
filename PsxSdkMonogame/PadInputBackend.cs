using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;

namespace PsxSdkMonogame;

// JUSTIFICATION: PSX hardware adaptation only
// RELATION: the sixteen button masks of a PlayStation digital controller, in the layout the BIOS
// PAD driver writes into the buffer installed by PAD_init: (first status byte << 8) | second
// status byte. Closed from the game itself rather than assumed: FUN_8002165c @ 0x8002165C fills a
// table of fourteen masks per pad with exactly these values. L3 (0x0200) and R3 (0x0400) are the
// two absent from that table, which is correct for a digital pad. This is also what makes the
// FMV players' `PadRead(1) & 0x800` test read as Start.
public static class PadButton
{
    public const ushort L2 = 0x0001;
    public const ushort R2 = 0x0002;
    public const ushort L1 = 0x0004;
    public const ushort R1 = 0x0008;
    public const ushort Triangle = 0x0010;
    public const ushort Circle = 0x0020;
    public const ushort Cross = 0x0040;
    public const ushort Square = 0x0080;
    public const ushort Select = 0x0100;
    public const ushort L3 = 0x0200;
    public const ushort R3 = 0x0400;
    public const ushort Start = 0x0800;
    public const ushort Up = 0x1000;
    public const ushort Right = 0x2000;
    public const ushort Down = 0x4000;
    public const ushort Left = 0x8000;
}

// JUSTIFICATION: PSX hardware adaptation only
// RELATION: desktop replacement for the controller hardware that PAD_dr samples. It publishes the
// same 16-bit active-low halfword per port that the BIOS driver writes, so LibEtc.PadRead keeps
// returning its one's complement unchanged and no original control flow moves.
//
// Threading: the host samples the devices once per frame through Poll(), and the runtime only ever
// reads the published snapshot. Nothing here calls into MonoGame from the runtime thread.
//
// Do NOT read that as "the two threads never overlap". Poll() runs in Game1.Update, and the frame
// baton parks the runtime only between WaitFrameReadyAndPresent and ReleaseGame — both inside
// Game1.Draw — so across Update the runtime is running. A single volatile word tolerates that, but
// anything that reads state and then publishes based on it does not; see s_padGate below.
public static class PadInputBackend
{
    // JUSTIFICATION: PSX hardware adaptation only
    // RELATION: "no button pressed", both ports, in the active-low form the BIOS pad buffer holds.
    // Named rather than repeated because the mute latch below both publishes it and tests for it.
    private const uint AllReleased = 0xFFFFFFFF;

    private static volatile uint s_published = AllReleased;

    // JUSTIFICATION: PSX hardware adaptation only
    // RELATION: guards the latch and the publish as one operation.
    //
    // The two are NOT already serialised, and assuming they were is the mistake this comment
    // exists to prevent. Poll runs on the HOST thread from Game1.Update; MuteUntilRelease is
    // called from the RUNTIME thread, inside LoadExec. The frame baton parks the runtime only
    // between WaitFrameReadyAndPresent and ReleaseGame, and ReleaseGame is the last thing
    // Game1.Draw does — so the runtime runs freely right across the following Update. Without this
    // gate, a Poll that had already sampled a held word could store it AFTER MuteUntilRelease
    // returned, republishing for one frame exactly the state the latch exists to withhold, on
    // exactly the frame the incoming overlay first reads the pad.
    private static readonly object s_padGate = new();

    // JUSTIFICATION: PSX hardware adaptation only
    // RELATION: "no button pressed" for ONE port, the low halfword of AllReleased.
    private const ushort PortReleased = 0xFFFF;

    // JUSTIFICATION: PSX hardware adaptation only
    // RELATION: set at an overlay switch, cleared by the first sample in which THAT PORT reads
    // all-released. Every access is inside s_padGate, which is why they need no volatile.
    //
    // Per port, not per pad. The first version tested both ports as one 32-bit word, which meant a
    // button held on port 2 across an overlay switch kept port 1 muted as well — one player could
    // hold the other's controls hostage. The two ports are independent devices on the console and
    // are independent here; a press only ever needs withholding from the pad that made it.
    private static bool s_mutePort1;
    private static bool s_mutePort2;

    // JUSTIFICATION: backend MonoGame only
    // RELATION: opt-in trace of the sampled pad word, on the same DBZ_*_DIAG pattern as the rest of
    // the port. Prints only on change so a held button does not flood the console.
    private static readonly bool s_diag =
        System.Environment.GetEnvironmentVariable("DBZ_PAD_DIAG") == "1";

    private static uint s_lastTraced = 0xFFFFFFFF;

    // JUSTIFICATION: backend MonoGame only
    // RELATION: opt-in button mask OR-ed into port 1, so the pad path can be exercised without the
    // window holding keyboard focus. Windows refuses focus transfer to a background process, which
    // makes a synthetic-keystroke test unreliable; this injects at the same point the devices are
    // sampled, leaving PadRead and every original call site untouched. Value is the active-high
    // PSX mask, e.g. DBZ_PAD_FORCE=0x0800 holds Start.
    private static readonly ushort s_forced = ParseForcedMask();

    // JUSTIFICATION: backend MonoGame only
    private static ushort ParseForcedMask()
    {
        string raw = System.Environment.GetEnvironmentVariable("DBZ_PAD_FORCE");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return 0;
        }

        raw = raw.Trim();
        bool hex = raw.StartsWith("0x", System.StringComparison.OrdinalIgnoreCase);
        return ushort.TryParse(
            hex ? raw.Substring(2) : raw,
            hex ? System.Globalization.NumberStyles.HexNumber : System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture,
            out ushort mask)
            ? mask
            : (ushort)0;
    }

    // JUSTIFICATION: PSX hardware adaptation only
    // RELATION: sampled state of both ports, active-low exactly like the BIOS pad buffer. Port 1
    // occupies the low halfword: the runtime tests Start as `& 0x800` on the value PadRead returns
    // (PlayBandaiMovie @ 0x80020DE8 and RunFrameLoop @ 0x800587A8 both do), which places port 1 in
    // the low half.
    public static uint PublishedActiveLow => s_published;

    // JUSTIFICATION: backend MonoGame only
    // RELATION: publishes a pad word directly, for HEADLESS runs only, where Poll() never runs
    // because there is no host thread sampling a keyboard.
    //
    // WHY IT IS NEEDED. A headless diagnostic can boot an overlay and watch its state machines, but
    // several of those machines are waiting on a button and will sit still forever without one --
    // VS.EXE's RunBattleRound @ 0x80055F94 is the case that forced this: its two pad overrides at
    // 0x80056358 are the only writers in the whole overlay that clear CtxFlags bits 12/13 and
    // toggle bit 14, and until one of them fires the round body does nothing at all. A probe with
    // no way to press a button cannot tell "the port is wrong" from "nobody pressed anything".
    //
    // The argument is ACTIVE-LOW, the same convention as PublishedActiveLow and the BIOS buffer, so
    // a caller presses R1 on port 1 with `PressHeadless(~0x0800u)` and releases with
    // `PressHeadless(0xFFFFFFFFu)`. It takes the same lock Poll and MuteUntilRelease take, so a
    // headless caller cannot interleave with a host thread that happens to exist anyway; and it
    // deliberately does NOT touch the mute latches, because a headless caller has no overlay switch
    // to protect against.
    public static void PressHeadless(uint activeLow)
    {
        lock (s_padGate)
        {
            s_published = activeLow;
        }
    }

    // JUSTIFICATION: PSX hardware adaptation only
    // RELATION: makes one physical press reach exactly one overlay, which on the console is what
    // the drive's own seek time did for free.
    //
    // On the console an overlay switch costs about 1.6 s of disc access, so a button pressed to
    // end one overlay has long been released by the time the next one first polls the pad. Here
    // the two polls are about 66 ms apart — well inside a human keypress — so without this the
    // incoming overlay reads the outgoing overlay's press as its own and consumes it a second
    // time. That is not hypothetical: it is why one press used to skip BOTH startup movies.
    //
    // The port used to buy the gap back by modelling the disc latency (LibCd.WaitDiscLoad, since
    // removed): burning real frames to reproduce a wait that has no cause on desktop, where the
    // file is simply read. This does it on the side the problem is actually on. Called from the
    // four PsxSdkBridges.Activate* entry points, which every LoadExec passes through.
    //
    // The published word is set here as well as latched, and that matters: the caller is on the
    // runtime thread and the incoming overlay may read the pad before the host thread's next
    // Poll, so leaving the correction to Poll alone would leave one readable frame of the old
    // held word.
    //
    // Edge detection at the button tests would not do this job. TITLE.EXE and VS.EXE already
    // derive rising edges (ProcessPadInput @ 0x800578A8, and its VS.EXE twin FUN_80061800 @
    // 0x80061800), and both are defeated at exactly this moment: their previous-state global is 0
    // on the first frame of a fresh overlay, so a still-held button reads as a rising edge.
    // Withholding the state at the source closes the level tests and that phantom edge at once.
    public static void MuteUntilRelease()
    {
        lock (s_padGate)
        {
            s_mutePort1 = true;
            s_mutePort2 = true;
            s_published = AllReleased;
        }
    }

    // JUSTIFICATION: PSX hardware adaptation only
    // RELATION: the latch's only observable, and it exists to be tested rather than used. Nothing
    // in the transliterated runtime reads it. PadMuteValidation needs it because the published
    // word cannot show the latch CLEARING: with no key held, an armed latch and a cleared one both
    // publish AllReleased, so a bench watching only the published word would pass just as happily
    // against an implementation that never lets go.
    public static bool MuteActive
    {
        get
        {
            lock (s_padGate)
            {
                return s_mutePort1 || s_mutePort2;
            }
        }
    }

    // JUSTIFICATION: PSX hardware adaptation only
    // RELATION: the per-port latch state, exposed so the asymmetry can be tested. MuteActive alone
    // cannot show it: it is the OR of the two, so a latch that muted both ports forever and one
    // that correctly clears each on its own sample look identical through it.
    public static bool MutePort1Active
    {
        get
        {
            lock (s_padGate)
            {
                return s_mutePort1;
            }
        }
    }

    public static bool MutePort2Active
    {
        get
        {
            lock (s_padGate)
            {
                return s_mutePort2;
            }
        }
    }

    // JUSTIFICATION: PSX hardware adaptation only
    // RELATION: the BIOS pad driver's status byte at buffer offset +0, which the InitPAD path
    // reads as presence (0 = pad present). LibEtc's PadRead path has no equivalent — its single
    // 32-bit word carries buttons only — so this is published separately rather than folded into
    // PublishedActiveLow. Port 1 is always present because the keyboard is its device; port 2 is
    // present only when a second gamepad really is connected. Consumer: LibApi.WriteBiosPadBuffer,
    // and through it SELECT.EXE's FUN_800261E4 @ 0x800261E4.
    private static volatile bool s_port1Connected = true;
    private static volatile bool s_port2Connected;

    public static bool PublishedPort1Connected => s_port1Connected;

    public static bool PublishedPort2Connected => s_port2Connected;

    // JUSTIFICATION: backend MonoGame only
    // RELATION: called once per host frame, from the host thread, to sample keyboard and gamepad.
    public static void Poll()
    {
        ushort port1 = (ushort)(SamplePort(PlayerIndex.One, keyboardIsPort1: true) & ~s_forced);
        ushort port2 = SamplePort(PlayerIndex.Two, keyboardIsPort1: false);

        // The devices are read above, outside the gate, because they are the host's own API and
        // must not be called with a lock held. Everything the latch touches is decided here, in
        // one indivisible step: whichever of Poll and MuteUntilRelease enters second re-reads the
        // latch it actually finds, so neither can undo the other. See s_padGate above for why the
        // two really do race.
        //
        // The release is tested against the halfword that would be PUBLISHED, DBZ_PAD_FORCE
        // included. That is deliberate: a forced mask stands for a button held down, and a button
        // held down is precisely what should keep that port's latch shut.
        //
        // Each port clears on its own sample, so one player releasing does not un-mute the other
        // and one player holding does not keep the other muted.
        lock (s_padGate)
        {
            if (s_mutePort1)
            {
                if (port1 == PortReleased)
                {
                    s_mutePort1 = false;
                }
                else
                {
                    port1 = PortReleased;
                }
            }

            if (s_mutePort2)
            {
                if (port2 == PortReleased)
                {
                    s_mutePort2 = false;
                }
                else
                {
                    port2 = PortReleased;
                }
            }

            s_published = (uint)(port2 << 16) | port1;
        }

        s_port1Connected = true;
        s_port2Connected = GamePad.GetState(PlayerIndex.Two).IsConnected;

        uint sampled = s_published;

        if (s_diag && sampled != s_lastTraced)
        {
            s_lastTraced = sampled;
            System.Console.WriteLine($"[pad] active-low={sampled:X8} PadRead={~sampled:X8}");
        }
    }

    // JUSTIFICATION: backend MonoGame only
    // RELATION: maps one desktop device pair to the PSX digital-pad halfword. The returned value is
    // active-low, matching the hardware: a set bit means the button is released.
    private static ushort SamplePort(PlayerIndex player, bool keyboardIsPort1)
    {
        ushort pressed = 0;

        GamePadState gamepad = GamePad.GetState(player);
        if (gamepad.IsConnected)
        {
            if (gamepad.DPad.Up == ButtonState.Pressed) pressed |= PadButton.Up;
            if (gamepad.DPad.Down == ButtonState.Pressed) pressed |= PadButton.Down;
            if (gamepad.DPad.Left == ButtonState.Pressed) pressed |= PadButton.Left;
            if (gamepad.DPad.Right == ButtonState.Pressed) pressed |= PadButton.Right;
            if (gamepad.Buttons.A == ButtonState.Pressed) pressed |= PadButton.Cross;
            if (gamepad.Buttons.B == ButtonState.Pressed) pressed |= PadButton.Circle;
            if (gamepad.Buttons.X == ButtonState.Pressed) pressed |= PadButton.Square;
            if (gamepad.Buttons.Y == ButtonState.Pressed) pressed |= PadButton.Triangle;
            if (gamepad.Buttons.LeftShoulder == ButtonState.Pressed) pressed |= PadButton.L1;
            if (gamepad.Buttons.RightShoulder == ButtonState.Pressed) pressed |= PadButton.R1;
            if (gamepad.Triggers.Left > 0.5f) pressed |= PadButton.L2;
            if (gamepad.Triggers.Right > 0.5f) pressed |= PadButton.R2;
            if (gamepad.Buttons.Start == ButtonState.Pressed) pressed |= PadButton.Start;
            if (gamepad.Buttons.Back == ButtonState.Pressed) pressed |= PadButton.Select;
            if (gamepad.Buttons.LeftStick == ButtonState.Pressed) pressed |= PadButton.L3;
            if (gamepad.Buttons.RightStick == ButtonState.Pressed) pressed |= PadButton.R3;
        }

        if (keyboardIsPort1)
        {
            KeyboardState keys = Keyboard.GetState();
            if (keys.IsKeyDown(Keys.Up)) pressed |= PadButton.Up;
            if (keys.IsKeyDown(Keys.Down)) pressed |= PadButton.Down;
            if (keys.IsKeyDown(Keys.Left)) pressed |= PadButton.Left;
            if (keys.IsKeyDown(Keys.Right)) pressed |= PadButton.Right;
            if (keys.IsKeyDown(Keys.X)) pressed |= PadButton.Cross;
            if (keys.IsKeyDown(Keys.D)) pressed |= PadButton.Circle;
            if (keys.IsKeyDown(Keys.Z)) pressed |= PadButton.Square;
            if (keys.IsKeyDown(Keys.S)) pressed |= PadButton.Triangle;
            if (keys.IsKeyDown(Keys.A)) pressed |= PadButton.L1;
            if (keys.IsKeyDown(Keys.F)) pressed |= PadButton.R1;
            if (keys.IsKeyDown(Keys.Q)) pressed |= PadButton.L2;
            if (keys.IsKeyDown(Keys.R)) pressed |= PadButton.R2;
            if (keys.IsKeyDown(Keys.Enter)) pressed |= PadButton.Start;
            if (keys.IsKeyDown(Keys.Space)) pressed |= PadButton.Select;
        }

        return (ushort)~pressed;
    }
}
