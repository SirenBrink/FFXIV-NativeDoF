using FFXIVClientStructs.FFXIV.Client.Graphics.PostEffect;

namespace NativeDof;

internal sealed record RenderSettings(bool Apply, bool CameraFocus, float Distance, float Aperture,
    bool Background = false, float BlurStart = 15, float BlurEnd = 60, float Strength = 0.15f)
{
    public static readonly RenderSettings Off = new(false, true, 5, 8);
    public static RenderSettings Create(bool apply, bool cameraFocus, float distance, float aperture,
        bool background = false, float blurStart = 15, float blurEnd = 60, float strength = 0.15f)
    {
        var start = FiniteClamp(blurStart, 1, 499, 15);
        return new(apply, cameraFocus, FiniteClamp(distance, 0.5f, 500, 5), FiniteClamp(aperture, 1.4f, 32, 8),
            background, start, FiniteClamp(blurEnd, start + 0.5f, 500, Math.Max(60, start + 0.5f)),
            FiniteClamp(strength, 0, 1, 0.15f));
    }
    private static float FiniteClamp(float x, float min, float max, float fallback) =>
        float.IsFinite(x) ? Math.Clamp(x, min, max) : fallback;
}

internal static unsafe class DofMemory
{
    public static bool Ready(PostEffectManager* manager)
    {
        if (manager == null) return false;
        // Native setup and rendering both require all effects initialized.
        if (manager->InitializedEffects != ulong.MaxValue) return false;
        if (manager->SceneInput == null || manager->Depth == null) return false;
        if (!ChainReady(&manager->DepthOfFieldCoCChain) || !ChainReady(&manager->UpdatedDepthOfFieldChain)) return false;
        var values = &manager->DepthOfField;
        return float.IsFinite(values->CocNormalizationDivisor) && values->CocNormalizationDivisor > 0
            && (*(byte*)&values->UseUpdatedDepthOfField) <= 1
            && (*(byte*)&values->UseManualDepthOfField) <= 1
            && (*(byte*)&values->UseFocusDistanceOverride) <= 1;
    }

    private static bool ChainReady(PostEffectChain* chain) =>
        chain->Parts != null && chain->PartCount is > 0 and <= 32;
}

// Scope is entirely inside one native render call, on that call's thread.
// Only fields owned by the override are restored; other effects retain native changes.
internal unsafe ref struct DofOverride
{
    private readonly PostEffectManager* manager;
    private readonly PostEffectFlags originalDofBit;
    private readonly PostEffectDepthOfFieldParameters saved;
    private readonly bool background;

    public DofOverride(PostEffectManager* address, RenderSettings settings)
    {
        manager = address;
        originalDofBit = manager->Flags & PostEffectFlags.DepthOfField;
        saved = manager->DepthOfField;
        background = settings.Background;
        ref var parameters = ref manager->DepthOfField;
        parameters.UseUpdatedDepthOfField = true;
        parameters.UseManualDepthOfField = background;
        if (background)
        {
            parameters.NearFocusDistance = 0.5f;
            parameters.NearBlurRate = 0;
            parameters.FarFocusDistance = settings.BlurStart;
            parameters.FarBlurDistance = settings.BlurEnd;
            parameters.FarBlurRate = settings.Strength;
        }
        parameters.UseFocusDistanceOverride = !settings.CameraFocus;
        parameters.FocusDistance = settings.Distance;
        parameters.FNumber = settings.Aperture;
        manager->Flags |= PostEffectFlags.DepthOfField;
    }

    public void Dispose()
    {
        ref var parameters = ref manager->DepthOfField;
        parameters.UseUpdatedDepthOfField = saved.UseUpdatedDepthOfField;
        parameters.UseManualDepthOfField = saved.UseManualDepthOfField;
        parameters.UseFocusDistanceOverride = saved.UseFocusDistanceOverride;
        parameters.FocusDistance = saved.FocusDistance;
        parameters.FNumber = saved.FNumber;
        if (background)
        {
            parameters.NearFocusDistance = saved.NearFocusDistance;
            parameters.NearBlurRate = saved.NearBlurRate;
            parameters.FarFocusDistance = saved.FarFocusDistance;
            parameters.FarBlurDistance = saved.FarBlurDistance;
            parameters.FarBlurRate = saved.FarBlurRate;
        }
        manager->Flags = (manager->Flags & ~PostEffectFlags.DepthOfField) | originalDofBit;
    }
}
