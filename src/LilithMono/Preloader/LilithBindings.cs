using System;
using System.IO;
using System.Collections.Generic;
using Mono.Cecil;

// BepInEx 5 invokes this class before Unity loads the assemblies. The
// manifest is compiled from actual references, never a player-writable list.
public static class LilithBindings
{
    private static readonly HashSet<string> Patched = new HashSet<string>(StringComparer.Ordinal);
    public static IEnumerable<string> TargetDLLs
    {
        get
        {
            foreach (var name in RestoreStrippedUnity.TargetDLLs) yield return name;
            yield return "Assembly-CSharp.dll";
            yield return "spine-unity.dll";
        }
    }

    public static void Initialize()
    {
        AppDomain.CurrentDomain.SetData("Lilith.Mono.Bindings", null);
        Patched.Clear();
        RestoreStrippedUnity.ValidatePlayer(BepInEx.Paths.GameRootPath, BepInEx.Paths.ManagedPath);
    }

    public static void Patch(AssemblyDefinition assembly)
    {
        var module = assembly.MainModule;
        // BepInEx supplies a fresh Cecil resolver per module. The game root
        // is not the managed directory containing referenced parameter enums.
        if (module.AssemblyResolver is BaseAssemblyResolver resolver)
            resolver.AddSearchDirectory(BepInEx.Paths.ManagedPath);
        if (module.Name == "Assembly-CSharp.dll" || module.Name == "spine-unity.dll")
            ExposeReferencedMembers(module);
        else RestoreStrippedUnity.Apply(assembly);
        Patched.Add(module.Name);
    }

    public static void Finish()
    {
        if (!Patched.SetEquals(TargetDLLs))
            throw new InvalidOperationException("Some Lilith Mono bindings were skipped.");
        AppDomain.CurrentDomain.SetData("Lilith.Mono.Bindings", "2021.3.45f2c1-v1");
    }

    private static void ExposeReferencedMembers(ModuleDefinition module)
    {
        var expected = new HashSet<string>(StringComparer.Ordinal);
        using (var manifest = typeof(LilithBindings).Assembly.GetManifestResourceStream(module.Name + ".access"))
        using (var reader = new StreamReader(manifest ?? throw new System.Resources.MissingManifestResourceException()))
        {
            if (reader.ReadLine() != module.Mvid.ToString()) throw new NotSupportedException("Game module changed.");
            string? item;
            while ((item=reader.ReadLine()) != null) expected.Add(item);
        }
        foreach (var type in module.GetTypes())
        {
            if (expected.Remove(type.FullName))
            {
                if (!type.IsNested) throw new InvalidDataException("Unexpected inaccessible top level class.");
                type.IsNestedPublic = true;
            }
            foreach (var method in type.Methods)
                if (expected.Remove(method.FullName)) method.IsPublic = true;
            foreach (var field in type.Fields)
            {
                if (!expected.Remove(field.FullName)) continue;
                // Unity deserializes scene/prefab data by field layout. Making
                // private runtime state public must not add serialized slots.
                if (!field.IsPublic && !field.IsStatic && !field.IsInitOnly && !field.IsLiteral)
                {
                    bool explicitlySerialized = false;
                    foreach (var attr in field.CustomAttributes)
                        if (attr.AttributeType.FullName == "UnityEngine.SerializeField" ||
                            attr.AttributeType.FullName == "UnityEngine.SerializeReference")
                            explicitlySerialized = true;
                    if (!explicitlySerialized) field.IsNotSerialized = true;
                }
                field.IsPublic = true;
            }
        }
        if (expected.Count != 0) throw new MissingMemberException("Missing Lilith Mono game members.");
    }
}
