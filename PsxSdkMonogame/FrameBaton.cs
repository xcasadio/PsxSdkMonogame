using System;
using System.Threading;

namespace PsxSdkMonogame;

// JUSTIFICATION: PSX hardware adaptation only — designed for the Parasite Eve port and recorded
// in that repository's docs/plan-vsync-baton-thread-2026-07-23.md, which is NOT in the DBZ tree.
//
// Adapts the PSX vertical-retrace wait (VSync) to a desktop host frame loop. On console, VSync(n)
// blocks until the next real vertical blank, which is also how the original game yields control
// back to the display hardware between frames — every blocking loop in a transliterated runtime
// relies on this to eventually let a new frame of input/display state through. Desktop VSync
// (LibEtc.cs) is a no-op, so without this adapter those loops would run to completion inside a
// single MonoGame Draw() call with no yield back to Update().
//
// Examples, per title, since this file is shared: in Parasite Eve SLUS_006.62, Func_801909b4's
// retry loop, its 1000-frame main loop, RunPublisherSplashSequence's 480-frame loop and the
// memory-card poll loop. In DBZ Legends SLPS_003.55, the two STR players' frame loops —
// PlayBandaiMovie @ 0x80020DE8 and PlayDbzOpeningMovie @ 0x80020A90, both spinning on VSync(4) —
// and RunFrameLoop @ 0x800587A8. None of the Parasite Eve symbols above exists in the DBZ port,
// and vice versa; the mechanism is what the two share.
//
// This class is a strict two-phase baton between exactly two threads — the game-logic thread
// running the transliterated runtime's entry point (SLUS_006_62.Main() in Parasite Eve,
// SLPS_003_55_exe.Main() through Game1.RunGameThread in DBZ Legends), and the MonoGame host
// thread. Only one side ever runs at a time DURING Draw, which is where the handoff lives:
// WaitFrameReadyAndPresent parks the host until the runtime reaches its next VSync, and
// ReleaseGame, the last baton call in Draw, lets it go again. Across the host's Update the runtime
// is running freely, so anything Update touches that the runtime also touches needs its own
// synchronisation — see PadInputBackend.s_padGate, which exists for exactly that reason.
// The baton preserves the original's single-threaded, one-frame-of-work-per-VSync semantics. The game
// thread is not a "background simulation" — it is the same blocking call stack as the original,
// just parked on a semaphore instead of a hardware interrupt wait.
//
// Orientation for Blocage 4 (GPU/render backend, NOT addressed by this class): the strict
// non-concurrency this baton guarantees means "publish the display state" and "actually present it"
// can safely be split across the two sides of the handoff — the game thread finishes writing
// whatever framebuffer/command-buffer state a future LoadImage/PutDispEnv/PutDrawEnv backend
// produces BEFORE calling YieldToHost (i.e. before VSync returns), and the host reads/presents it
// inside WaitFrameReadyAndPresent/ReleaseGame, with no risk of the game thread mutating that state
// concurrently. Concretely: the game thread must NEVER call MonoGame's GraphicsDevice (or anything
// touching the swapchain) directly — any real GPU emission belongs on the host thread, driven from
// inside WaitFrameReadyAndPresent's "present" step, reading state the game thread already finished
// publishing. This class doesn't need changes to support that; it's a property of where the
// GPU-backend code gets plugged in later, not of the baton itself.
public static class FrameBaton
{
    private static readonly SemaphoreSlim FrameReady = new(0, 1);
    private static readonly SemaphoreSlim MayContinue = new(0, 1);
    private static volatile Exception _fault;
    private static volatile bool _shutdown;
    private static volatile bool _runtimeCompleted;

    // JUSTIFICATION: backend MonoGame only — an unhandled exception on the game thread must still
    // surface to the host (this is essential for porting: a swallowed exception on a background
    // thread would silently freeze the game instead of showing the crash). The host polls this
    // once per frame and re-throws/exits.
    public static Exception PendingFault => _fault;

    // JUSTIFICATION: backend MonoGame only — lets the host retain the final published frame when
    // an incremental runtime slice reaches its explicit boundary instead of waiting forever.
    public static bool RuntimeCompleted => _runtimeCompleted;

    // JUSTIFICATION: PSX hardware adaptation only — called from the game-thread wrapper's catch
    // block. Records the fault AND releases the host's wait, so a crash occurring before the game
    // thread ever reaches its first VSync doesn't leave the host deadlocked on
    // WaitFrameReadyAndPresent() forever.
    public static void CaptureFault(Exception exception)
    {
        _fault = exception;
        FrameReady.Release();
    }

    // JUSTIFICATION: backend MonoGame only — wakes a host waiting for the next VSync when the
    // translated runtime returns normally at an intentional incremental-port boundary.
    public static void CompleteRuntime()
    {
        _runtimeCompleted = true;
        FrameReady.Release();
    }

    // JUSTIFICATION: PSX hardware adaptation only — called from VSync (LibEtc.cs). Signals
    // the host that a frame of game-thread work is done, then blocks until the host has presented
    // and releases it for the next frame — the desktop equivalent of waiting for the next vertical
    // blank. Throws GameShutdownException if the host requested shutdown while parked, so the game
    // thread unwinds its call stack cleanly (through the translittered runtime's real call frames)
    // instead of being killed mid-instruction.
    // JUSTIFICATION: backend MonoGame only — lets an offline bench drive runtime code that waits
    // on the vertical retrace. With no host thread there is nobody to release the baton, so the
    // first VSync would block for ever and a bench could never reach a frame loop at all.
    // The budget bounds the run: once that many yields have happened the game thread unwinds
    // through GameShutdownException, exactly as it does when the window closes.
    public static bool RunHeadless;
    public static int HeadlessFrameBudget;
    private static int s_headlessYields;

    // JUSTIFICATION: backend MonoGame only
    // RELATION: how far a headless run has got, and a place for a bench to act on that.
    //
    // A headless diagnostic drives no host thread, so it has no per-frame moment of its own and no
    // way to press a button, close a lid or watch a value at a chosen frame. Several of the
    // machines these benches exist to observe are waiting on exactly such an event -- VS.EXE's
    // RunBattleRound sits still until one of its two pad overrides fires -- so without a hook a
    // bench cannot tell a broken port from an unpressed button.
    //
    // The hook runs on the GAME thread, inside the yield, before the budget is tested, and it is
    // null in every non-headless run. ResetHeadless clears it, so one bench cannot leak a hook into
    // the next.
    public static int HeadlessFrameIndex => s_headlessYields;

    public static System.Action<int>? HeadlessFrameHook;

    public static void ResetHeadless(int frameBudget)
    {
        RunHeadless = true;
        HeadlessFrameBudget = frameBudget;
        s_headlessYields = 0;
        HeadlessFrameHook = null;
    }

    public static void YieldToHost()
    {
        if (RunHeadless)
        {
            s_headlessYields++;
            HeadlessFrameHook?.Invoke(s_headlessYields);
            if (HeadlessFrameBudget > 0 && s_headlessYields >= HeadlessFrameBudget)
            {
                throw new GameShutdownException();
            }

            return;
        }

        FrameReady.Release();
        MayContinue.Wait();

        if (_shutdown)
        {
            throw new GameShutdownException();
        }
    }

    // JUSTIFICATION: backend MonoGame only — called from GameRemaster.OnExiting (host thread).
    // Requests a clean stop: sets the shutdown flag and, if the game thread is currently parked in
    // YieldToHost, releases it so it observes the flag and unwinds via GameShutdownException instead
    // of leaving the host to Join() a thread that's blocked forever.
    public static void RequestShutdown()
    {
        _shutdown = true;
        MayContinue.Release();
    }

    // JUSTIFICATION: backend MonoGame only — called once per host Draw(); blocks until the game
    // thread has reached its next VSync (a full logical frame of game-thread work is ready).
    public static void WaitFrameReadyAndPresent()
    {
        FrameReady.Wait();
    }

    // JUSTIFICATION: backend MonoGame only — called once per host Draw(), after presenting, to let
    // the game thread compute the next frame.
    public static void ReleaseGame()
    {
        MayContinue.Release();
    }
}

// JUSTIFICATION: backend MonoGame only — private-to-the-baton control-flow signal used to unwind
// the game thread's call stack cleanly on shutdown (see FrameBaton.RequestShutdown/YieldToHost).
// Not a fault: RunGameThread (GameRemaster.cs) catches this separately from real exceptions and
// does not report it via FrameBaton.CaptureFault.
public sealed class GameShutdownException : Exception
{
}
