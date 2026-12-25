using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;

namespace BraidDB.Mapping.Generator;

internal static class ModelExtractor
{
    private const string NodeAttributeName = "BraidDB.GraphNodeAttribute";
    private const string RelationshipAttributeName = "BraidDB.GraphRelationshipAttribute";
    private const string PropertyAttributeName = "BraidDB.GraphPropertyAttribute";
    private const string IdAttributeName = "BraidDB.GraphIdAttribute";
    private const string IgnoreAttributeName = "BraidDB.GraphIgnoreAttribute";

    public static ExtractionResult ExtractNode(GeneratorAttributeSyntaxContext context, CancellationToken cancellationToken)
        => Extract(context, isRelationship: false, cancellationToken);

    public static ExtractionResult ExtractRelationship(GeneratorAttributeSyntaxContext context, CancellationToken cancellationToken)
        => Extract(context, isRelationship: true, cancellationToken);

    private static ExtractionResult Extract(GeneratorAttributeSyntaxContext context, bool isRelationship, CancellationToken cancellationToken)
    {
        var diagnostics = new List<Diagnostic>();
        var symbol = context.TargetSymbol as INamedTypeSymbol;
        var typeLocation = symbol?.Locations.FirstOrDefault() ?? Location.None;
        if (symbol is null) return new ExtractionResult(null, diagnostics, typeLocation);
        cancellationToken.ThrowIfCancellationRequested();

        var fullName = symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var typeDisplay = symbol.ToDisplayString();
        if (symbol.TypeKind != TypeKind.Class || symbol.IsStatic || symbol.TypeParameters.Length > 0 || IsGenericContainingType(symbol))
        {
            Report(diagnostics, GeneratorDiagnostics.InvalidTypeDeclaration, typeLocation, typeDisplay);
            return new ExtractionResult(null, diagnostics, typeLocation);
        }

        if (!IsAccessible(symbol))
        {
            Report(diagnostics, GeneratorDiagnostics.InaccessibleType, typeLocation, typeDisplay);
            return new ExtractionResult(null, diagnostics, typeLocation);
        }

        var attribute = context.Attributes.FirstOrDefault();
        if (attribute is null) return new ExtractionResult(null, diagnostics, typeLocation);
        var graphName = GetFirstStringArgument(attribute);
        if (string.IsNullOrEmpty(graphName)) graphName = symbol.Name;
        if (string.IsNullOrWhiteSpace(graphName))
        {
            Report(diagnostics, GeneratorDiagnostics.InvalidAttributeArgument, typeLocation, typeDisplay, "graph name must not be empty or whitespace");
            return new ExtractionResult(null, diagnostics, typeLocation);
        }

        var additionalLabels = new List<string>();
        string? sourceTypeFullName = null;
        string? targetTypeFullName = null;
        if (!isRelationship)
        {
            foreach (var label in GetStringArrayNamedArgument(attribute, "AdditionalLabels"))
            {
                if (string.IsNullOrWhiteSpace(label))
                {
                    Report(diagnostics, GeneratorDiagnostics.InvalidAttributeArgument, typeLocation, typeDisplay, "AdditionalLabels entries must not be empty or whitespace");
                    return new ExtractionResult(null, diagnostics, typeLocation);
                }

                if (string.Equals(label, graphName, StringComparison.Ordinal))
                {
                    Report(diagnostics, GeneratorDiagnostics.InvalidAttributeArgument, typeLocation, typeDisplay, $"additional label '{label}' repeats the primary label");
                    return new ExtractionResult(null, diagnostics, typeLocation);
                }

                if (!additionalLabels.Contains(label, StringComparer.Ordinal)) additionalLabels.Add(label);
            }
        }
        else
        {
            var compilation = context.SemanticModel.Compilation;
            var relationshipDefinition = compilation.GetTypeByMetadataName("BraidDB.IRelationship`2");
            if (relationshipDefinition is null)
            {
                Report(diagnostics, GeneratorDiagnostics.InvalidRelationshipInterface, typeLocation, typeDisplay, "BraidDB.IRelationship<TFrom,TTo> is not referenced");
                return new ExtractionResult(null, diagnostics, typeLocation);
            }

            var interfaces = symbol.AllInterfaces
                .Where(candidate => SymbolEqualityComparer.Default.Equals(candidate.OriginalDefinition, relationshipDefinition))
                .ToArray();
            if (interfaces.Length != 1)
            {
                var detail = interfaces.Length == 0
                    ? "no IRelationship<TFrom,TTo> interface was found"
                    : "more than one IRelationship<TFrom,TTo> interface was found";
                Report(diagnostics, GeneratorDiagnostics.InvalidRelationshipInterface, typeLocation, typeDisplay, detail);
                return new ExtractionResult(null, diagnostics, typeLocation);
            }

            sourceTypeFullName = interfaces[0].TypeArguments[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            targetTypeFullName = interfaces[0].TypeArguments[1].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        }

        var publicConstructors = symbol.InstanceConstructors
            .Where(constructor => constructor.DeclaredAccessibility == Accessibility.Public)
            .ToArray();

        var propertySymbols = CollectPublicProperties(symbol);
        var properties = new List<PropertyModel>();
        var propertySymbolsByClrName = new Dictionary<string, IPropertySymbol>(StringComparer.Ordinal);
        var graphPropertyNames = new HashSet<string>(StringComparer.Ordinal);
        var keyProperties = new List<PropertyModel>();
        var hasError = false;

        foreach (var property in propertySymbols)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (FindAttribute(property, IgnoreAttributeName) is not null) continue;

            var propertyLocation = property.Locations.FirstOrDefault() ?? typeLocation;
            var settable = property.SetMethod is not null && property.SetMethod.DeclaredAccessibility == Accessibility.Public;
            var boundToConstructor = publicConstructors.Any(constructor =>
                constructor.Parameters.Any(parameter => string.Equals(parameter.Name, property.Name, StringComparison.OrdinalIgnoreCase)));
            if (!settable && !boundToConstructor)
            {
                Report(diagnostics, GeneratorDiagnostics.GetterOnlyIgnored, propertyLocation, typeDisplay, property.Name);
                continue;
            }

            var idAttribute = FindAttribute(property, IdAttributeName);
            var propertyAttribute = FindAttribute(property, PropertyAttributeName);
            var isKey = idAttribute is not null;
            var graphPropertyName = propertyAttribute is null ? null : GetFirstStringArgument(propertyAttribute);
            if (string.IsNullOrEmpty(graphPropertyName)) graphPropertyName = property.Name;
            if (string.IsNullOrWhiteSpace(graphPropertyName))
            {
                Report(diagnostics, GeneratorDiagnostics.InvalidAttributeArgument, propertyLocation, $"{typeDisplay}.{property.Name}", "[GraphProperty] name must not be empty or whitespace");
                hasError = true;
                continue;
            }

            var resolvedGraphName = graphPropertyName!;
            var required = isKey || GetNamedBool(propertyAttribute, "Required");
            var indexed = isKey || GetNamedBool(propertyAttribute, "Indexed");
            var unique = isKey || GetNamedBool(propertyAttribute, "Unique");

            var typeRef = ClassifyType(property.Type, out var typeDisplayText);
            if (typeRef is null)
            {
                Report(diagnostics, GeneratorDiagnostics.UnsupportedPropertyType, propertyLocation, typeDisplay, property.Name, typeDisplayText);
                hasError = true;
                continue;
            }

            if (typeRef.Kind == "List" && (indexed || unique))
            {
                Report(diagnostics, GeneratorDiagnostics.IndexedList, propertyLocation, typeDisplay, property.Name);
                hasError = true;
                continue;
            }

            if (isKey)
            {
                var nullableReferenceKey = property.Type.NullableAnnotation == NullableAnnotation.Annotated;
                var validKeyKind = !typeRef.IsNullableValue && !nullableReferenceKey
                    && (typeRef.Kind == "Guid" || typeRef.Kind == "String" || typeRef.Kind == "Int32" || typeRef.Kind == "Int64");
                if (!validKeyKind)
                {
                    Report(diagnostics, GeneratorDiagnostics.InvalidKeyType, propertyLocation, typeDisplay, property.Name);
                    hasError = true;
                    continue;
                }
            }

            if (!graphPropertyNames.Add(resolvedGraphName))
            {
                Report(diagnostics, GeneratorDiagnostics.DuplicateGraphProperty, propertyLocation, typeDisplay, resolvedGraphName);
                hasError = true;
                continue;
            }

            var propertyModel = new PropertyModel(
                property.Name,
                resolvedGraphName,
                typeRef,
                isKey,
                required,
                indexed,
                unique,
                settable);
            properties.Add(propertyModel);
            propertySymbolsByClrName[property.Name] = property;
            if (isKey) keyProperties.Add(propertyModel);
        }

        if (!isRelationship && keyProperties.Count != 1)
        {
            Report(
                diagnostics,
                keyProperties.Count == 0 ? GeneratorDiagnostics.MissingKey : GeneratorDiagnostics.MultipleKeys,
                typeLocation,
                typeDisplay);
            hasError = true;
        }
        else if (isRelationship && keyProperties.Count > 1)
        {
            Report(diagnostics, GeneratorDiagnostics.MultipleKeys, typeLocation, typeDisplay);
            hasError = true;
        }

        ConstructorBindingModel? constructorBinding = null;
        var useParameterless = false;
        if (!hasError)
        {
            var allSettable = properties.All(property => property.IsSettable);
            var parameterless = publicConstructors.FirstOrDefault(constructor => constructor.Parameters.Length == 0);
            if (parameterless is not null && allSettable)
            {
                useParameterless = true;
            }
            else
            {
                var candidates = new List<(IMethodSymbol Constructor, string[] BoundProperties)>();
                foreach (var constructor in publicConstructors)
                {
                    if (constructor.Parameters.Length == 0) continue;
                    if (TryBindConstructor(constructor, properties, propertySymbolsByClrName, out var bound))
                        candidates.Add((constructor, bound));
                }

                if (candidates.Count == 0)
                {
                    Report(
                        diagnostics,
                        GeneratorDiagnostics.HydrationConstructor,
                        typeLocation,
                        typeDisplay,
                        "provide a public parameterless constructor with settable properties, or a public constructor whose parameter names and types match mapped properties and cover getter-only properties");
                    hasError = true;
                }
                else if (candidates.Count > 1)
                {
                    Report(
                        diagnostics,
                        GeneratorDiagnostics.HydrationConstructor,
                        typeLocation,
                        typeDisplay,
                        "multiple public constructors match mapped properties; keep one unambiguous constructor");
                    hasError = true;
                }
                else
                {
                    constructorBinding = new ConstructorBindingModel(candidates[0].BoundProperties);
                }
            }
        }

        if (hasError) return new ExtractionResult(null, diagnostics, typeLocation);

        var safeName = MakeSafeName(fullName);
        var typeModel = new TypeModel(
            isRelationship,
            fullName,
            safeName,
            graphName!,
            additionalLabels,
            properties,
            keyProperties.Count == 1 ? keyProperties[0] : null,
            constructorBinding,
            useParameterless,
            sourceTypeFullName,
            targetTypeFullName,
            typeLocation);
        return new ExtractionResult(typeModel, diagnostics, typeLocation);
    }

    private static bool TryBindConstructor(
        IMethodSymbol constructor,
        IReadOnlyList<PropertyModel> properties,
        Dictionary<string, IPropertySymbol> propertySymbols,
        out string[] boundProperties)
    {
        var bound = new List<string>(constructor.Parameters.Length);
        foreach (var parameter in constructor.Parameters)
        {
            if (parameter.RefKind != RefKind.None || parameter.IsParams) { boundProperties = Array.Empty<string>(); return false; }
            PropertyModel? match = null;
            foreach (var property in properties)
            {
                if (string.Equals(property.ClrName, parameter.Name, StringComparison.OrdinalIgnoreCase))
                {
                    match = property;
                    break;
                }
            }

            if (match is null || bound.Contains(match.ClrName, StringComparer.Ordinal))
            {
                boundProperties = Array.Empty<string>();
                return false;
            }

            var propertySymbol = propertySymbols[match.ClrName];
            if (!SymbolEqualityComparer.Default.Equals(parameter.Type, propertySymbol.Type))
            {
                boundProperties = Array.Empty<string>();
                return false;
            }

            bound.Add(match.ClrName);
        }

        foreach (var property in properties)
        {
            if (!property.IsSettable && !bound.Contains(property.ClrName, StringComparer.Ordinal))
            {
                boundProperties = Array.Empty<string>();
                return false;
            }
        }

        boundProperties = bound.ToArray();
        return true;
    }

    private static List<IPropertySymbol> CollectPublicProperties(INamedTypeSymbol symbol)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<IPropertySymbol>();
        for (var current = symbol; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
        {
            foreach (var member in current.GetMembers())
            {
                if (member is not IPropertySymbol property) continue;
                if (!seen.Add(property.Name)) continue;
                if (property.IsStatic || property.IsIndexer || property.DeclaredAccessibility != Accessibility.Public) continue;
                if (property.GetMethod is null || property.GetMethod.DeclaredAccessibility != Accessibility.Public) continue;
                result.Add(property);
            }
        }

        result.Sort(static (left, right) => string.CompareOrdinal(left.Name, right.Name));
        return result;
    }

    private static TypeRefModel? ClassifyType(ITypeSymbol declaredType, out string typeDisplay)
    {
        typeDisplay = declaredType.ToDisplayString();
        return ClassifyCore(declaredType, isElement: false);
    }

    private static TypeRefModel? ClassifyCore(ITypeSymbol declaredType, bool isElement)
    {
        var type = declaredType;
        var nullableValue = false;
        if (type is INamedTypeSymbol nullableNamed && nullableNamed.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T && nullableNamed.TypeArguments.Length == 1)
        {
            if (isElement) return null;
            nullableValue = true;
            type = nullableNamed.TypeArguments[0];
        }

        if (isElement && type.NullableAnnotation == NullableAnnotation.Annotated) return null;
        var fullName = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

        if (type.TypeKind == TypeKind.Enum)
        {
            var enumModel = BuildEnumModel((INamedTypeSymbol)type);
            return new TypeRefModel("Enum", fullName, true, nullableValue, enumModel, null);
        }

        var scalarKind = type.SpecialType switch
        {
            SpecialType.System_Boolean => "Boolean",
            SpecialType.System_SByte => "SByte",
            SpecialType.System_Byte => "Byte",
            SpecialType.System_Int16 => "Int16",
            SpecialType.System_UInt16 => "UInt16",
            SpecialType.System_Int32 => "Int32",
            SpecialType.System_UInt32 => "UInt32",
            SpecialType.System_Int64 => "Int64",
            SpecialType.System_UInt64 => "UInt64",
            SpecialType.System_Single => "Single",
            SpecialType.System_Double => "Double",
            SpecialType.System_Decimal => "Decimal",
            SpecialType.System_String => "String",
            SpecialType.System_DateTime => "DateTime",
            _ => null
        };
        if (scalarKind is not null)
            return new TypeRefModel(scalarKind, fullName, type.IsValueType, nullableValue, null, null);

        if (type is INamedTypeSymbol named && named.ContainingNamespace?.ToDisplayString() == "System")
        {
            switch (named.MetadataName)
            {
                case "Guid":
                    return new TypeRefModel("Guid", fullName, true, nullableValue, null, null);
                case "DateOnly":
                    return new TypeRefModel("DateOnly", fullName, true, nullableValue, null, null);
                case "TimeOnly":
                    return new TypeRefModel("TimeOnly", fullName, true, nullableValue, null, null);
                case "DateTimeOffset":
                    return new TypeRefModel("DateTimeOffset", fullName, true, nullableValue, null, null);
                case "TimeSpan":
                    return new TypeRefModel("TimeSpan", fullName, true, nullableValue, null, null);
                case "ReadOnlyMemory`1":
                    if (named.TypeArguments.Length == 1 && named.TypeArguments[0].SpecialType == SpecialType.System_Byte)
                        return new TypeRefModel("ReadOnlyMemoryBytes", fullName, true, nullableValue, null, null);
                    return null;
            }
        }

        if (type is IArrayTypeSymbol array)
        {
            if (array.Rank != 1) return null;
            if (array.ElementType.SpecialType == SpecialType.System_Byte)
                return new TypeRefModel("BytesArray", fullName, false, false, null, null);
            var element = ClassifyCore(array.ElementType, isElement: true);
            if (element is null || element.IsList) return null;
            return new TypeRefModel("List", fullName, false, false, null, element);
        }

        if (type is INamedTypeSymbol collection && collection.ContainingNamespace?.ToDisplayString() == "System.Collections.Generic")
        {
            var definition = collection.OriginalDefinition.MetadataName;
            if ((definition == "List`1" || definition == "IReadOnlyList`1") && collection.TypeArguments.Length == 1)
            {
                var element = ClassifyCore(collection.TypeArguments[0], isElement: true);
                if (element is null || element.IsList) return null;
                var collectionFullName = collection.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                return new TypeRefModel("List", collectionFullName, false, false, null, element);
            }
        }

        return null;
    }

    private static EnumModel BuildEnumModel(INamedTypeSymbol enumType)
    {
        var isFlags = enumType.GetAttributes().Any(attribute =>
            attribute.AttributeClass?.ToDisplayString() == "System.FlagsAttribute");
        var members = new List<EnumMemberModel>();
        foreach (var member in enumType.GetMembers().OfType<IFieldSymbol>())
        {
            if (member.IsImplicitlyDeclared || !member.HasConstantValue) continue;
            var value = ToUInt64(member.ConstantValue);
            var isSingleBit = value != 0 && (value & (value - 1)) == 0;
            var valueKey = Convert.ToString(member.ConstantValue, CultureInfo.InvariantCulture) ?? string.Empty;
            members.Add(new EnumMemberModel(member.Name, valueKey, isSingleBit));
        }

        return new EnumModel(
            enumType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            isFlags,
            members.ToArray());
    }

    private static ulong ToUInt64(object? value)
    {
        switch (value)
        {
            case sbyte sb: return unchecked((ulong)(long)sb);
            case byte b: return b;
            case short s: return unchecked((ulong)(long)s);
            case ushort us: return us;
            case int i: return unchecked((ulong)(long)i);
            case uint ui: return ui;
            case long l: return unchecked((ulong)l);
            case ulong ul: return ul;
            default: return 0;
        }
    }

    private static bool IsAccessible(INamedTypeSymbol symbol)
    {
        for (var current = symbol; current is not null; current = current.ContainingType)
        {
            if (current.DeclaredAccessibility != Accessibility.Public && current.DeclaredAccessibility != Accessibility.Internal)
                return false;
        }

        return true;
    }

    private static bool IsGenericContainingType(INamedTypeSymbol symbol)
    {
        for (var current = symbol.ContainingType; current is not null; current = current.ContainingType)
        {
            if (current.TypeParameters.Length > 0) return true;
        }

        return false;
    }

    private static AttributeData? FindAttribute(ISymbol symbol, string fullName)
        => symbol.GetAttributes().FirstOrDefault(attribute => attribute.AttributeClass?.ToDisplayString() == fullName);

    private static string? GetFirstStringArgument(AttributeData attribute)
    {
        if (attribute.ConstructorArguments.Length == 0) return null;
        return attribute.ConstructorArguments[0].Value as string;
    }

    private static bool GetNamedBool(AttributeData? attribute, string name)
    {
        if (attribute is null) return false;
        foreach (var argument in attribute.NamedArguments)
        {
            if (argument.Key == name) return argument.Value.Value is bool value && value;
        }

        return false;
    }

    private static IEnumerable<string> GetStringArrayNamedArgument(AttributeData attribute, string name)
    {
        foreach (var argument in attribute.NamedArguments)
        {
            if (argument.Key != name || argument.Value.Kind != TypedConstantKind.Array) continue;
            foreach (var element in argument.Value.Values)
            {
                if (element.Value is string value) yield return value;
            }
        }
    }

    private static string MakeSafeName(string fullName)
    {
        const string prefix = "global::";
        var name = fullName.StartsWith(prefix, StringComparison.Ordinal) ? fullName.Substring(prefix.Length) : fullName;
        var chars = name.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            var c = chars[i];
            if (!char.IsLetterOrDigit(c) && c != '_') chars[i] = '_';
        }

        return new string(chars);
    }

    private static void Report(List<Diagnostic> diagnostics, DiagnosticDescriptor descriptor, Location location, params object[] args)
        => diagnostics.Add(Diagnostic.Create(descriptor, location, args));
}
