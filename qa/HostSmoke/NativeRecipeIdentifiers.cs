using System;
using System.Collections;
using System.Linq;

public static partial class StartupHook
{
    private static Type OutputRecipeType(object document)
    {
        var parameter = document.GetType().GetMethod("ResetOutputRecipes", Flags)!.GetParameters().Single().ParameterType;
        return parameter.IsArray ? parameter.GetElementType()! : parameter.GetGenericArguments().Single();
    }

    private static Array SnapshotOutputRecipes(object document)
    {
        var originals = ((IEnumerable)Prop(document, "OutputRecipes")!).Cast<object>().ToArray();
        var snapshot = Array.CreateInstance(OutputRecipeType(document), originals.Length);
        Array.Copy(originals, snapshot, originals.Length);
        return snapshot;
    }

    private static void SetOutputRecipes(object document, params string[] names)
    {
        var type = OutputRecipeType(document);
        if (type == typeof(string))
        {
            Call(document, "ResetOutputRecipes", (object)names);
            return;
        }
        var core = AppDomain.CurrentDomain.GetAssemblies().Single(assembly => assembly.GetName().Name == "P1.C1.Core");
        var converter = core.GetType("P1.C1.Core.DestinationProcessing.RecipeIdentifierConverter", true)!
            .GetMethod("GetRecipeIdentifierFromCombinedName", [typeof(string)])!;
        var identifiers = Array.CreateInstance(type, names.Length);
        for (int i = 0; i < names.Length; i++) identifiers.SetValue(converter.Invoke(null, [names[i]]), i);
        Call(document, "ResetOutputRecipes", (object)identifiers);
    }
}
