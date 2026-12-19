#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using Mono.Cecil;
using Mono.Cecil.Cil;

// Compiled into the BepInEx preloader and reused to produce build references.
// This class never loads UnityEngine or writes to the game's installation.
// Only the managed side of existing Unity 2021.3 public bindings is restored.
// Signatures: https://github.com/Unity-Technologies/UnityCsReference/tree/2021.3
public static class RestoreStrippedUnity
{
    private const string PlayerHash = "3013DD2D66EF1C4E5B564BFD4CC6C9CCE55A51A1F4B866D76501A2B5BEC38452";
    private static readonly Dictionary<string, string> Modules = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        { "UnityEngine.CoreModule.dll", "28b381f2-fa8f-48da-97fd-5f63790dfb6e" },
        { "UnityEngine.AudioModule.dll", "471e175a-c705-487f-9fc6-327c4de53d0b" },
        { "UnityEngine.Physics2DModule.dll", "7e8b0655-f4f4-4743-aaf7-6ee76bf3caa2" },
        { "UnityEngine.InputLegacyModule.dll", "90523e80-e25f-4a1a-b2b9-8339ed6fe08e" },
        { "UnityEngine.UIModule.dll", "e51d7cb9-bff6-4e8e-a4bc-7f21a3810a50" }
    };

    public static IEnumerable<string> TargetDLLs => Modules.Keys;
    private static bool validated;

    // A method name alone does not verify an ABI. A changed player or managed
    // module must be reviewed before any of the declarations become available.
    public static void ValidatePlayer(string gameRoot) =>
        ValidatePlayer(gameRoot, Path.Combine(gameRoot, "Lilith_Data", "Managed"));

    public static void ValidatePlayer(string gameRoot, string managed)
    {
        validated = false;
        using (var sha = SHA256.Create())
        using (var file = File.OpenRead(Path.Combine(gameRoot, "UnityPlayer.dll")))
        {
            if (BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "") != PlayerHash)
                throw new NotSupportedException("Unsupported UnityPlayer build. Review the Mono bindings first.");
        }
        foreach (var name in TargetDLLs)
        {
            using (var module = ModuleDefinition.ReadModule(Path.Combine(managed, name)))
                CheckModule(module);
        }
        validated = true;
    }

    private static void CheckModule(ModuleDefinition module)
    {
        if (!Modules.TryGetValue(module.Name, out var expected) || module.Mvid != new Guid(expected))
            throw new NotSupportedException("Unsupported Unity module " + module.Name);
    }

    public static void Apply(AssemblyDefinition assembly)
    {
        if (!validated) throw new InvalidOperationException("Validate the installed player first.");
        var module = assembly.MainModule;
        CheckModule(module);
        var types = module.TypeSystem;
        switch (module.Name)
        {
            case "UnityEngine.CoreModule.dll":
                RestoreCore(module);
                break;
            case "UnityEngine.Physics2DModule.dll":
                RestorePhysics(module);
                break;
            case "UnityEngine.InputLegacyModule.dll":
                AddProperty(Require(module, "Input"), "anyKeyDown", types.Boolean, true, false, true);
                break;
            case "UnityEngine.UIModule.dll":
                var canvas = Require(module, "Canvas");
                AddProperty(canvas, "targetDisplay", types.Int32, false, true);
                AddProperty(canvas, "pixelPerfect", types.Boolean, false, true);
                break;
            case "UnityEngine.AudioModule.dll":
                var source = Require(module, "AudioSource");
                AddProperty(source, "spatialBlend", types.Single, false, true);
                // The mixer group is an opaque native reference. Never
                // instantiate it or replace the game's own audio sources.
                var group = new TypeDefinition("UnityEngine.Audio", "AudioMixerGroup",
                    TypeAttributes.Public | TypeAttributes.BeforeFieldInit, Require(module, "Audio.AudioMixer").BaseType);
                module.Types.Add(group);
                AddProperty(source, "outputAudioMixerGroup", group, true, true);
                break;
        }
    }

    private static void RestorePhysics(ModuleDefinition module)
    {
        var mode = new TypeDefinition("UnityEngine", "CollisionDetectionMode2D",
            TypeAttributes.Public | TypeAttributes.Sealed, Require(module, "RigidbodyType2D").BaseType);
        module.Types.Add(mode);
        mode.Fields.Add(new FieldDefinition("value__",
            FieldAttributes.Public | FieldAttributes.SpecialName | FieldAttributes.RTSpecialName, module.TypeSystem.Int32));
        const FieldAttributes literal = FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal | FieldAttributes.HasDefault;
        mode.Fields.Add(new FieldDefinition("Discrete", literal, mode) { Constant = 0 });
        mode.Fields.Add(new FieldDefinition("Continuous", literal, mode) { Constant = 1 });
        AddProperty(Require(module, "Rigidbody2D"), "collisionDetectionMode", mode, true, true);
    }

    private static void RestoreCore(ModuleDefinition module)
    {
        var types = module.TypeSystem;
        var renderer = Require(module, "Renderer");
        ExposeGetter(renderer, "sortingGroupID");
        ExposeGetter(Require(module, "Rendering.SortingGroup"), "invalidSortingGroupID");
        AddProperty(renderer, "forceRenderingOff", types.Boolean, true, false);
        AddBinding(Require(module, "SortingLayer"), "IsValid", types.Boolean, true, types.Int32);
        AddBinding(Require(module, "Texture2D"), "GetPixels32", new ArrayType(Require(module, "Color32")), false, types.Int32);

        var resolution = Require(module, "Resolution");
        var getter = AddMethod(resolution, "get_refreshRate", types.Int32, false);
        var refresh = new PropertyDefinition("refreshRate", PropertyAttributes.None, types.Int32) { GetMethod = getter };
        resolution.Properties.Add(refresh);
        var reader = getter.Body.GetILProcessor();
        reader.Emit(OpCodes.Ldarg_0);
        reader.Emit(OpCodes.Ldfld, RequireIntField(resolution, "m_RefreshRate"));
        reader.Emit(OpCodes.Ret);

        var scene = Require(module, "SceneManagement.Scene");
        var validate = AddBinding(scene, "IsValidInternal", types.Boolean, true, types.Int32);
        validate.IsPrivate = true;
        var isValid = AddMethod(scene, "IsValid", types.Boolean, false).Body.GetILProcessor();
        isValid.Emit(OpCodes.Ldarg_0);
        isValid.Emit(OpCodes.Ldfld, RequireIntField(scene, "m_Handle"));
        isValid.Emit(OpCodes.Call, validate);
        isValid.Emit(OpCodes.Ret);
    }

    private static TypeDefinition Require(ModuleDefinition module, string type) =>
        module.GetType("UnityEngine." + type) ?? throw new TypeLoadException(type);

    private static FieldDefinition RequireIntField(TypeDefinition type, string name)
    {
        foreach (var field in type.Fields)
            if (field.Name == name && !field.IsStatic && field.FieldType.MetadataType == MetadataType.Int32)
                return field;
        throw new MissingFieldException(type.FullName, name);
    }

    private static void ExposeGetter(TypeDefinition owner, string name)
    {
        foreach (var property in owner.Properties)
        {
            if (property.Name != name || property.GetMethod == null) continue;
            property.GetMethod.IsPublic = true;
            return;
        }
        throw new MissingMemberException(owner.FullName, name);
    }

    private static void AddProperty(TypeDefinition owner, string name, TypeReference type, bool read, bool write, bool isStatic = false)
    {
        PropertyDefinition? property = null;
        foreach (var existing in owner.Properties)
            if (existing.Name == name) property = existing;
        if (property == null)
        {
            property = new PropertyDefinition(name, PropertyAttributes.None, type);
            owner.Properties.Add(property);
        }
        if (property.PropertyType.FullName != type.FullName)
            throw new InvalidOperationException("Unexpected type of " + owner.FullName + "." + name);
        if (read) property.GetMethod = AddBinding(owner, "get_" + name, type, isStatic);
        if (write) property.SetMethod = AddBinding(owner, "set_" + name, owner.Module.TypeSystem.Void, isStatic, type);
    }

    private static MethodDefinition AddMethod(TypeDefinition owner, string name, TypeReference result, bool isStatic)
    {
        foreach (var existing in owner.Methods)
            if (existing.Name == name)
                throw new InvalidOperationException("Unexpected existing method " + owner.FullName + "." + name);
        var method = new MethodDefinition(name, MethodAttributes.Public | MethodAttributes.HideBySig, result);
        if (isStatic) method.IsStatic = true;
        method.HasThis = !isStatic;
        method.IsSpecialName = name.StartsWith("get_", StringComparison.Ordinal) || name.StartsWith("set_", StringComparison.Ordinal);
        owner.Methods.Add(method);
        return method;
    }

    private static MethodDefinition AddBinding(TypeDefinition owner, string name, TypeReference result, bool isStatic,
        params TypeReference[] parameters)
    {
        var method = AddMethod(owner, name, result, isStatic);
        method.ImplAttributes = MethodImplAttributes.InternalCall;
        foreach (var type in parameters) method.Parameters.Add(new ParameterDefinition(type));
        return method;
    }
}
