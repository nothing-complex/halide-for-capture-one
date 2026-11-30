using System;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;

internal static class NativeRecipeScale
{
    internal static Func<TGeometry, TImage, TRecipe, int, bool, TResult> Bind<TGeometry, TImage, TRecipe, TResult>(Type helpers)
    {
        const string name = "CreateScaleCalcTakingQuickProofIntoAccount";
        var arguments = new[] { typeof(TImage), typeof(TRecipe), typeof(int) };
        var methods = helpers.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(method => method.Name == name && method.ReturnType == typeof(TResult))
            .Select(method => (Method: method, Parameters: method.GetParameters()))
            .Where(entry => entry.Parameters.Length is 5 or 6 && entry.Parameters.Skip(1).Take(3)
                .Select(parameter => parameter.ParameterType).SequenceEqual(arguments)).ToArray();
        var legacy = methods.SingleOrDefault(entry => entry.Parameters.Length == 5
            && entry.Parameters[0].ParameterType == typeof(TGeometry) && entry.Parameters[4].ParameterType == typeof(bool)).Method;
        if (legacy is not null)
            return legacy.CreateDelegate<Func<TGeometry, TImage, TRecipe, int, bool, TResult>>();

        var (current, parameters) = methods.SingleOrDefault(entry => entry.Parameters.Length == 6
            && entry.Parameters[0].ParameterType.Name == "IVariantGeometryTransformer"
            && entry.Parameters[4].ParameterType is { IsEnum: true, Name: "ScaleByArea" }
            && entry.Parameters[5].ParameterType.Name == "ICProcessSettings" && entry.Parameters[5].HasDefaultValue);
        if (current is null)
            throw new MissingMethodException(helpers.FullName, name);
        var area = parameters[4].ParameterType;
        var activeCrop = Enum.Parse(area, "ActiveCrop");
        var fullCrop = Enum.Parse(area, "FullCrop");
        var defaultSettings = parameters[5].DefaultValue;
        return (geometry, image, recipe, preview, ignoreCrop) => (TResult)current.Invoke(null,
            new object?[] { geometry, image, recipe, preview, ignoreCrop ? fullCrop : activeCrop, defaultSettings })!;
    }
}

internal static class NativeRecipeFileFormat
{
    internal static Func<TRecipe, TFormat> Bind<TRecipe, TFormat>()
    {
        var recipe = typeof(TRecipe);
        // FileType moved from IBasicProcessingSettings to IFileTypeProcessSettings.
        var getter = recipe.GetInterfaces().Prepend(recipe)
            .Select(contract => contract.GetProperty("FileType", BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .SingleOrDefault(property => property?.PropertyType == typeof(TFormat) && property.GetMethod is not null)?.GetMethod
            ?? throw new MissingMemberException(recipe.FullName, "FileType");
        return getter.CreateDelegate<Func<TRecipe, TFormat>>();
    }
}

internal static class NativeRecipeContentCredentials<TRecipe>
{
    private static readonly Func<TRecipe, bool> ReadIncluded = Bind();

    internal static void RequireUnsigned(TRecipe recipe, string recipeName)
    {
        if (ReadIncluded(recipe))
            throw new InvalidOperationException($"Export Recipe '{recipeName}' requests Content Credentials. "
                + "Spektrafilm does not sign its rendered files. Turn off Include Content Credentials for the recipe "
                + "or turn off Spektrafilm for the selected images to let Capture One sign the export.");
    }

    private static Func<TRecipe, bool> Bind()
    {
        var recipe = typeof(TRecipe);
        var contract = recipe.GetInterfaces().Prepend(recipe)
            .SingleOrDefault(type => type.Name == "IContentCredentialsProcessSettings");
        if (contract is null) return static _ => false;
        var include = contract.GetProperty("IncludeContentCredentials", BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        if (include?.PropertyType != typeof(bool) || include.GetMethod is null || include.GetIndexParameters().Length != 0)
            throw new InvalidOperationException("Capture One’s Export Recipe Content Credentials setting has an unsupported shape.");
        return include.GetMethod.CreateDelegate<Func<TRecipe, bool>>();
    }
}

internal static class NativeRecipeMaskChannels<TRecipe>
{
    private static readonly Func<TRecipe, bool> Included = Bind();

    internal static bool Requested(TRecipe recipe, string format) =>
        format is ("Psd" or "Psb") && Included(recipe);

    private static Func<TRecipe, bool> Bind()
    {
        var contract = typeof(TRecipe).GetInterfaces().Prepend(typeof(TRecipe))
            .SingleOrDefault(type => type.Name == "IMetadataProcessingSettings");
        // 16.4 has the metadata interface but predates mask channel export.
        var property = contract?.GetProperty("IncludeMasksAsAlphaChannels", BindingFlags.Public | BindingFlags.Instance);
        if (property is null) return static _ => false;
        if (property.PropertyType != typeof(bool) || property.GetMethod is null || property.GetIndexParameters().Length != 0)
            throw new InvalidOperationException("Capture One’s Export Recipe mask channel setting has an unsupported shape.");
        return property.GetMethod.CreateDelegate<Func<TRecipe, bool>>();
    }
}

internal sealed class NativeBitmapMetadata<TDestination>
{
    private readonly FieldInfo? author;
    private readonly FieldInfo? sign;
    private readonly FieldInfo? withEdits;

    internal NativeBitmapMetadata()
    {
        var destination = typeof(TDestination);
        author = destination.GetField("c2paAuthor");
        sign = destination.GetField("c2paSign");
        withEdits = destination.GetField("c2paWithEdits");
        if (author is null && sign is null && withEdits is null)
            return;
        if (author is null || !typeof(SafeHandle).IsAssignableFrom(author.FieldType)
            || sign?.FieldType != typeof(bool) || withEdits?.FieldType != typeof(bool))
            throw new InvalidOperationException("Capture One’s bitmap metadata fields have an unsupported shape.");
    }

    internal bool RequiresAuthor => author is not null;

    internal TDestination SetUnsigned(TDestination destination, SafeHandle? emptyAuthor)
    {
        if (author is null)
            return destination;
        ArgumentNullException.ThrowIfNull(emptyAuthor);
        object boxed = destination!;
        author.SetValue(boxed, emptyAuthor);
        sign!.SetValue(boxed, false);
        withEdits!.SetValue(boxed, false);
        return (TDestination)boxed;
    }
}
