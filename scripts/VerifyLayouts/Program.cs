using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

// Read metadata only: do not load or execute the downloaded ClientStructs assembly.
// Verify that all required types, fields, and singleton accessors exist so compiling
// against the updated FFXIVClientStructs assembly picks up any shifted native offsets.
var expectedFields = new Dictionary<string, HashSet<string>> {
    ["FFXIVClientStructs.FFXIV.Client.Game.Camera"] = new() { "Distance", "ZoomMode" },
    ["FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager"] = new() { "Camera" },
    ["FFXIVClientStructs.FFXIV.Client.Graphics.PostEffect.PostEffectChain"] = new() { "Parts", "PartCount" },
    ["FFXIVClientStructs.FFXIV.Client.Graphics.PostEffect.PostEffectManager"] = new() {
        "DepthOfFieldCoCChain", "UpdatedDepthOfFieldChain",
        "SceneInput", "Depth", "InitializedEffects", "Flags", "DepthOfField" },
    ["FFXIVClientStructs.FFXIV.Client.Graphics.PostEffect.PostEffectDepthOfFieldParameters"] = new() {
        "UseUpdatedDepthOfField", "UseManualDepthOfField", "UseFocusDistanceOverride",
        "NearFocusDistance", "FarFocusDistance", "FarBlurDistance",
        "NearBlurRate", "FarBlurRate", "EffectMaskRate",
        "FocusDistance", "FNumber", "CocNormalizationDivisor",
        "PreviousFrameWeight", "PreviousRangeScale" },
    ["FFXIVClientStructs.FFXIV.Client.Graphics.PostEffect.PostEffectDepthOfFieldCocLut"] = new() {
        "FocusDistance", "FNumber", "DisableCoc" }
};
var expectedMethods = new Dictionary<string, HashSet<string>> {
    ["FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager"] = new() { "Instance" },
    ["FFXIVClientStructs.FFXIV.Client.Graphics.PostEffect.PostEffectManager"] = new() { "Instance" }
};

using var file = File.OpenRead(args[0]);
using var pe = new PEReader(file);
var md = pe.GetMetadataReader();
foreach (var h in md.TypeDefinitions) {
    var type = md.GetTypeDefinition(h);
    var name = md.GetString(type.Namespace) + "." + md.GetString(type.Name);
    if (expectedFields.TryGetValue(name, out var fields)) {
        foreach (var f in type.GetFields()) {
            fields.Remove(md.GetString(md.GetFieldDefinition(f).Name));
        }
        if (fields.Count != 0) throw new Exception($"Native fields missing on {name}: {string.Join(", ", fields)}");
        expectedFields.Remove(name);
    }
    if (expectedMethods.TryGetValue(name, out var methods)) {
        foreach (var m in type.GetMethods()) {
            methods.Remove(md.GetString(md.GetMethodDefinition(m).Name));
        }
        if (methods.Count != 0) throw new Exception($"Native methods missing on {name}: {string.Join(", ", methods)}");
        expectedMethods.Remove(name);
    }
}
if (expectedFields.Count != 0) throw new Exception($"Required native types missing: {string.Join(", ", expectedFields.Keys)}");
if (expectedMethods.Count != 0) throw new Exception($"Required native accessor types missing: {string.Join(", ", expectedMethods.Keys)}");
Console.WriteLine("PASS: all required FFXIVClientStructs types, fields, and accessors are present");
