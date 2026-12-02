using System.Runtime.InteropServices;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Client.Graphics.PostEffect;
using NativeDof;

unsafe class Program
{
    private static int checks;
    private static void Check(bool value, string message)
    {
        if (!value) throw new Exception(message);
        checks++;
    }
    static void Main()
    {
        var close = new CloseFocusPolicy();
        var backgroundProfile = RenderSettings.Create(true, false, 7, 8, true, 15, 60, 0.35f);
        Check(close.Select(backgroundProfile, true, 3, 2, 1.4f) == backgroundProfile, "Zoomed out preserves profile");
        var closeResult = close.Select(backgroundProfile, true, 2, 2, 1.4f);
        Check(close.Active && closeResult.CameraFocus && !closeResult.Background && closeResult.Aperture == 1.4f,
            "Close zoom replaces curve with strong native look-at focus");
        Check(close.Select(backgroundProfile, true, 2.4f, 2, 1.4f).CameraFocus && close.Active, "Close threshold hysteresis");
        Check(close.Select(backgroundProfile, true, 2.6f, 2, 1.4f) == backgroundProfile && !close.Active, "Zoom out restores original profile");
        Check(close.Select(backgroundProfile, false, 1, 2, 1.4f) == backgroundProfile, "Unchecked override preserves profile");
        close.Select(backgroundProfile, true, 1, 2, 1.4f);
        Check(close.Select(RenderSettings.Off, true, 1, 2, 1.4f) == RenderSettings.Off && !close.Active, "Suspension overrides close focus");
        Check(close.Select(backgroundProfile, true, float.NaN, 2, 1.4f) == backgroundProfile, "Missing camera preserves profile");
        Check(close.Select(backgroundProfile, true, 0, 2, 1.4f) == backgroundProfile, "Invalid camera distance rejected");
        var policy = new ActivationPolicy();
        var eligible = new ActivationContext(true, true, false, false, false, false, false);
        Check(policy.Evaluate(eligible, true, false, false, 2, 10) == "Waiting: activation delay", "Enable starts delay");
        Check(policy.Evaluate(eligible, true, false, false, 2, 11.9) != ActivationPolicy.Active, "Delay not shortened by updates");
        Check(policy.Evaluate(eligible, true, false, false, 2, 12) == ActivationPolicy.Active, "Delay expires at boundary");
        Check(policy.Evaluate(eligible with { Combat = true }, true, false, false, 2, 13) == "Suspended: combat", "Combat suspends immediately");
        Check(policy.Evaluate(eligible, true, false, false, 2, 14) != ActivationPolicy.Active, "Combat exit restarts delay");
        Check(policy.Evaluate(eligible with { Combat = true }, false, false, false, 2, 16) == ActivationPolicy.Active, "Enabled combat profile does not suspend");
        Check(policy.Evaluate(eligible with { Duty = true }, false, true, false, 0, 17) == "Suspended: duty", "Duty rule overrides combat permission");
        Check(policy.Evaluate(eligible with { Mounted = true }, false, false, true, 0, 18) == "Suspended: mounted", "Mount suspension");
        Check(policy.Evaluate(eligible with { FirstPerson = true }, false, false, false, 0, 19) == "Suspended: first-person camera", "First person always suspends");
        Check(policy.Evaluate(eligible with { GameBlocked = true }, false, false, false, 0, 20).StartsWith("Suspended: cutscene"), "Game-owned scenes always suspend");
        Check(policy.Evaluate(eligible with { Enabled = false }, false, false, false, 0, 21) == "Off", "Manual off overrides all rules");
        Check(policy.Evaluate(eligible with { Available = false }, false, false, false, 0, 22) == "Unavailable", "Unsupported backend cannot activate");
        Check(policy.Evaluate(eligible, true, true, true, float.NaN, 23) == ActivationPolicy.Active, "Invalid delay repaired");
        Check(ActivationPolicy.CleanDelay(-1) == 0 && ActivationPolicy.CleanDelay(999) == 30, "Delay bounded");

        var managerSize = sizeof(PostEffectManager);
        Check(managerSize > 0, "PostEffectManager struct size positive");
        byte* raw = stackalloc byte[managerSize];
        new Span<byte>(raw, managerSize).Fill(0xA5);
        var manager = (PostEffectManager*)raw;
        manager->DepthOfField = new PostEffectDepthOfFieldParameters
        {
            UseUpdatedDepthOfField = false,
            UseManualDepthOfField = true,
            UseFocusDistanceOverride = false,
            FocusDistance = 12,
            FNumber = 8,
            CocNormalizationDivisor = 33,
            EffectMaskRate = 0.5f,
        };
        manager->Flags = (PostEffectFlags)0x4000;
        var baseline = new ReadOnlySpan<byte>(raw, managerSize).ToArray();
        using (var scope = new DofOverride(manager, RenderSettings.Create(true, false, 6, 2.8f)))
        {
            Check(manager->Flags == ((PostEffectFlags)0x4000 | PostEffectFlags.DepthOfField), "Only DoF flag enabled");
            Check(manager->DepthOfField.UseUpdatedDepthOfField && !manager->DepthOfField.UseManualDepthOfField && manager->DepthOfField.UseFocusDistanceOverride,
                "Physical DoF with manual focus");
            Check(manager->DepthOfField.FocusDistance == 6 && manager->DepthOfField.FNumber == 2.8f, "Requested settings applied");
            Check(manager->DepthOfField.CocNormalizationDivisor == 33 && manager->DepthOfField.EffectMaskRate == 0.5f, "Native tuning preserved");
        }
        Check(new ReadOnlySpan<byte>(raw, managerSize).SequenceEqual(baseline), "Exact restoration and neighboring memory preserved");
        try
        {
            using var scope = new DofOverride(manager, RenderSettings.Create(true, true, 5, 8, true, 15, 60, 0.35f));
            Check(manager->DepthOfField.UseManualDepthOfField && manager->DepthOfField.NearBlurRate == 0, "Background curve disables foreground blur");
            Check(manager->DepthOfField.FarFocusDistance == 15 && manager->DepthOfField.FarBlurDistance == 60 && manager->DepthOfField.FarBlurRate == 0.35f,
                "Background range and strength applied independently of aperture");
            throw new InvalidOperationException("Simulated curve render failure");
        }
        catch (InvalidOperationException) { }
        Check(new ReadOnlySpan<byte>(raw, managerSize).SequenceEqual(baseline), "Curve fields restored on exception");
        var curve = RenderSettings.Create(true, true, 5, 8, true, 499, float.NaN, float.PositiveInfinity);
        Check(curve.BlurEnd > curve.BlurStart && curve.Strength == 0.15f, "Non-finite curve inputs repaired without singular range");
        curve = RenderSettings.Create(true, true, 5, 8, true, 30, 10, 2);
        Check(curve.BlurEnd == 30.5f && curve.Strength == 1, "Reversed curve range and excessive strength bounded");
        try
        {
            using var scope = new DofOverride(manager, RenderSettings.Create(true, true, 6, 2.8f));
            Check(!manager->DepthOfField.UseFocusDistanceOverride, "Native camera focus selected");
            manager->Flags |= PostEffectFlags.Vignetting;
            manager->DepthOfField.PreviousFrameWeight = 0.9f;
            throw new InvalidOperationException("Simulated render exception");
        }
        catch (InvalidOperationException) { }
        Check(manager->Flags == ((PostEffectFlags)0x4000 | PostEffectFlags.Vignetting), "Restoration preserves other effects' flag changes");
        Check(manager->DepthOfField.FNumber == 8 && manager->DepthOfField.FocusDistance == 12, "Exception restores owned parameters");
        Check(manager->DepthOfField.PreviousFrameWeight == 0.9f, "Unowned parameter changes retained");
        manager->Flags |= PostEffectFlags.DepthOfField;
        using (var scope = new DofOverride(manager, RenderSettings.Off)) { }
        Check((manager->Flags & PostEffectFlags.DepthOfField) != 0, "Originally enabled DoF remains enabled");
        var clamped = RenderSettings.Create(true, false, float.NaN, float.PositiveInfinity);
        Check(clamped.Distance == 5 && clamped.Aperture == 8, "Non-finite inputs repaired");
        clamped = RenderSettings.Create(true, false, -20, 999);
        Check(clamped.Distance == 0.5f && clamped.Aperture == 32, "Inputs bounded");
        Check(!DofMemory.Ready(null), "Null manager rejected");
        new Span<byte>(raw, managerSize).Clear();
        Check(!DofMemory.Ready(manager), "Uninitialized resources rejected");
        manager->InitializedEffects = ulong.MaxValue;
        manager->SceneInput = (Texture*)1;
        manager->Depth = (Texture*)1;
        manager->DepthOfFieldCoCChain.Parts = (PostEffectPart**)1;
        manager->DepthOfFieldCoCChain.PartCount = 1;
        manager->UpdatedDepthOfFieldChain.Parts = (PostEffectPart**)1;
        manager->UpdatedDepthOfFieldChain.PartCount = 1;
        manager->DepthOfField.CocNormalizationDivisor = 33;
        Check(DofMemory.Ready(manager), "Ready resources accepted");
        manager->UpdatedDepthOfFieldChain.PartCount = 33;
        Check(!DofMemory.Ready(manager), "Invalid chain rejected");
        Console.WriteLine($"PASS: {checks} checks (activation transitions, layout, restoration, exception path, input validation, resource gating).");
    }
}
