using System.Runtime.InteropServices;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Graphics.PostEffect;

namespace NativeDof;

internal sealed unsafe class NativeBackend : IDisposable
{
    private const string SceneSignature = "40 53 57 41 54 41 55 48 83 EC 58 65 48 8B 04 25 58 00 00 00 4C 8B E9 8B 15";
    private const string RenderSignature = "48 89 5C 24 08 48 89 6C 24 10 48 89 74 24 18 57 41 54 41 55 41 56 41 57 48 83 EC 20 44 8B 0D";
    private const int DefaultSceneSkipByteOffset = 0x38358;
    private const int DefaultSceneOverrideIntOffset = 0x3834C;
    private const int MainView = 0x1E;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void RenderDelegate(nint renderer, byte drawScene, int view);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SceneDelegate(nint renderer);
    private Hook<RenderDelegate>? hook;
    private Hook<SceneDelegate>? sceneHook;
    private readonly int sceneSkipByteOffset = DefaultSceneSkipByteOffset;
    private readonly int sceneOverrideIntOffset = DefaultSceneOverrideIntOffset;
    private readonly IPluginLog log;
    private RenderSettings settings = RenderSettings.Off;
    private long renderCalls;
    private long appliedCalls;
    private long worldSceneCalls;
    private long resourceSkips;
    private long sceneCalls;
    private long sceneOverrides;
    private int cocDisabled = -1;
    private float effectiveFocus;
    private float effectiveAperture;
    private uint flagsAtWorldEntry;
    private uint flagsAtSceneEnd;
    private int lastDrawScene;
    private int lastView = -1;
    private string status = "Starting";
    [ThreadStatic] private static bool insideOverride;
    public bool Available => sceneHook != null;
    public float CameraDistance
    {
        get
        {
            if (!Available) return float.NaN;
            var manager = CameraManager.Instance();
            var camera = manager == null ? null : manager->Camera;
            return camera == null ? float.NaN : camera->Distance;
        }
    }
    public bool IsFirstPerson
    {
        get
        {
            if (!Available) return false;
            var manager = CameraManager.Instance();
            var camera = manager == null ? null : manager->Camera;
            return camera != null && camera->ZoomMode == CameraZoomMode.FirstPerson;
        }
    }
    public long RenderCalls => Interlocked.Read(ref renderCalls);
    public long AppliedCalls => Interlocked.Read(ref appliedCalls);
    public int LastView => Volatile.Read(ref lastView);
    public long WorldSceneCalls => Interlocked.Read(ref worldSceneCalls);
    public long ResourceSkips => Interlocked.Read(ref resourceSkips);
    public long SceneOverrides => Interlocked.Read(ref sceneOverrides);
    public int CocDisabled => Volatile.Read(ref cocDisabled);
    public float EffectiveFocus => Volatile.Read(ref effectiveFocus);
    public float EffectiveAperture => Volatile.Read(ref effectiveAperture);
    public string Status => Volatile.Read(ref status);

    public NativeBackend(IGameInteropProvider interop, ISigScanner scanner, IPluginLog pluginLog)
    {
        log = pluginLog;
        try
        {
            if (!scanner.TryScanText(SceneSignature, out var sceneAddress))
                throw new InvalidOperationException("Scene render signature not found in current game build; native access disabled.");

            if (TryReadSceneGuardOffsets(sceneAddress, out var skipOffset, out var overrideOffset))
            {
                sceneSkipByteOffset = skipOffset;
                sceneOverrideIntOffset = overrideOffset;
            }

            sceneHook = interop.HookFromAddress<SceneDelegate>(sceneAddress, SceneDetour);
            sceneHook.Enable();

            if (scanner.TryScanText(RenderSignature, out var renderAddress))
            {
                hook = interop.HookFromAddress<RenderDelegate>(renderAddress, RenderDetour);
                hook.Enable();
            }

            status = hook != null
                ? "Signatures resolved; observing renders (effect off)"
                : "Scene signature resolved (diagnostics hook unavailable; effect off)";
            log.Information("Native DoF 0.1.10: resolved scene signature (guard offsets 0x{Skip:X}/0x{Override:X}); First-person suspension enabled.",
                sceneSkipByteOffset, sceneOverrideIntOffset);
        }
        catch (Exception ex)
        {
            sceneHook?.Dispose();
            sceneHook = null;
            hook?.Dispose();
            hook = null;
            status = ex.Message;
            log.Error(ex, "Native DoF backend unavailable");
        }
    }

    private static bool TryReadSceneGuardOffsets(nint sceneAddress, out int skipByteOffset, out int overrideIntOffset)
    {
        skipByteOffset = 0;
        overrideIntOffset = 0;
        var bytes = new ReadOnlySpan<byte>((void*)sceneAddress, 160);
        for (var i = 0; i <= bytes.Length - 8; i++)
        {
            // cmp byte ptr [r13+disp32], 0  -> 41 80 BD <disp32> 00
            if (skipByteOffset == 0 && bytes[i] == 0x41 && bytes[i + 1] == 0x80 && bytes[i + 2] == 0xBD && bytes[i + 7] == 0x00)
            {
                var candidate = MemoryMarshal.Read<int>(bytes.Slice(i + 3, 4));
                if (candidate is > 0x1000 and < 0x100000) skipByteOffset = candidate;
            }
            // cmp dword ptr [r13+disp32], -1 -> 41 83 BD <disp32> FF
            if (overrideIntOffset == 0 && bytes[i] == 0x41 && bytes[i + 1] == 0x83 && bytes[i + 2] == 0xBD && bytes[i + 7] == 0xFF)
            {
                var candidate = MemoryMarshal.Read<int>(bytes.Slice(i + 3, 4));
                if (candidate is > 0x1000 and < 0x100000) overrideIntOffset = candidate;
            }
            if (skipByteOffset != 0 && overrideIntOffset != 0) return true;
        }
        return false;
    }

    public void Publish(RenderSettings value) => Volatile.Write(ref settings, value);

    public void ReportDiagnostics(string activity)
    {
        var current = Volatile.Read(ref settings);
        log.Information($"Native DoF diagnostics: activity={activity}; requested={current.Apply}; "
            + $"renders={RenderCalls}; worldScene={WorldSceneCalls}; applied={AppliedCalls}; "
            + $"resourceSkips={ResourceSkips}; lastView=0x{LastView:X}; drawScene={Volatile.Read(ref lastDrawScene)}; "
            + $"scenes={Interlocked.Read(ref sceneCalls)}; sceneOverrides={SceneOverrides}; "
            + $"worldFlags=0x{Volatile.Read(ref flagsAtWorldEntry):X}; endFlags=0x{Volatile.Read(ref flagsAtSceneEnd):X}; "
            + $"cocDisabled={CocDisabled}; effectiveFocus={EffectiveFocus:F3}; effectiveAperture={EffectiveAperture:F2}; "
            + $"cameraFocus={current.CameraFocus}; distance={current.Distance:F2}; aperture={current.Aperture:F2}; "
            + $"background={current.Background}; blurStart={current.BlurStart:F2}; blurEnd={current.BlurEnd:F2}; strength={current.Strength:F2}; status={Status}");
    }

    private void SceneDetour(nint renderer)
    {
        Interlocked.Increment(ref sceneCalls);
        var current = Volatile.Read(ref settings);
        // Native normal-scene branch guards; cover preparation, all world passes,
        // and final DoF-dependent submission before restoring the original state.
        if (!current.Apply || insideOverride || IsFirstPerson || *(byte*)(renderer + sceneSkipByteOffset) != 0
            || *(int*)(renderer + sceneOverrideIntOffset) != -1)
        {
            sceneHook!.Original(renderer);
            return;
        }
        var manager = PostEffectManager.Instance();
        if (!DofMemory.Ready(manager))
        {
            Interlocked.Increment(ref resourceSkips);
            Volatile.Write(ref status, "Waiting for native DoF resources");
            sceneHook!.Original(renderer);
            return;
        }
        insideOverride = true;
        try
        {
            using var scope = new DofOverride(manager, current);
            sceneHook!.Original(renderer);
            Volatile.Write(ref flagsAtSceneEnd, (uint)manager->Flags);
            Interlocked.Increment(ref sceneOverrides);
            Volatile.Write(ref status, "Full-scene native DoF override applied");
        }
        finally { insideOverride = false; }
    }

    private void RenderDetour(nint renderer, byte drawScene, int view)
    {
        Interlocked.Increment(ref renderCalls);
        Volatile.Write(ref lastView, view);
        Volatile.Write(ref lastDrawScene, drawScene);
        if (drawScene != 0 && view == MainView) Interlocked.Increment(ref worldSceneCalls);
        if (!insideOverride || drawScene == 0 || view != MainView)
        {
            hook!.Original(renderer, drawScene, view);
            return;
        }
        var manager = PostEffectManager.Instance();
        if (manager == null)
        {
            hook!.Original(renderer, drawScene, view);
            return;
        }
        Volatile.Write(ref flagsAtWorldEntry, (uint)manager->Flags);
        hook!.Original(renderer, drawScene, view);
        Interlocked.Increment(ref appliedCalls);
        // Observe the CoC consumer, not just the manager values we supplied.
        var parts = manager->DepthOfFieldCoCChain.Parts;
        if (parts == null || manager->DepthOfFieldCoCChain.PartCount == 0) return;
        var coc = (PostEffectDepthOfFieldCocLut*)parts[0];
        if (coc == null) return;
        Volatile.Write(ref cocDisabled, coc->DisableCoc ? 1 : 0);
        Volatile.Write(ref effectiveFocus, coc->FocusDistance);
        Volatile.Write(ref effectiveAperture, coc->FNumber);
    }

    public void Dispose()
    {
        Publish(RenderSettings.Off);
        sceneHook?.Disable();
        hook?.Disable();
        sceneHook?.Dispose();
        sceneHook = null;
        hook?.Dispose();
        hook = null;
    }
}
