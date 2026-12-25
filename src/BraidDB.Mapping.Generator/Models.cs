using Microsoft.CodeAnalysis;

namespace BraidDB.Mapping.Generator;

internal sealed record EnumMemberModel(string Name, string ValueKey, bool IsSingleBit);

internal sealed record EnumModel(string FullName, bool IsFlags, IReadOnlyList<EnumMemberModel> Members);

internal sealed record TypeRefModel(
    string Kind,
    string FullName,
    bool IsValueType,
    bool IsNullableValue,
    EnumModel? Enum,
    TypeRefModel? Element)
{
    public bool IsList => Kind == "List";

    public bool IsReferenceType => !IsValueType;
}

internal sealed record PropertyModel(
    string ClrName,
    string GraphName,
    TypeRefModel TypeRef,
    bool IsKey,
    bool Required,
    bool Indexed,
    bool Unique,
    bool IsSettable);

internal sealed record ConstructorBindingModel(
    IReadOnlyList<string> ParameterPropertyClrNames);

internal sealed record TypeModel(
    bool IsRelationship,
    string FullClrName,
    string SafeName,
    string GraphName,
    IReadOnlyList<string> AdditionalLabels,
    IReadOnlyList<PropertyModel> Properties,
    PropertyModel? KeyProperty,
    ConstructorBindingModel? Constructor,
    bool UseParameterless,
    string? SourceTypeFullName,
    string? TargetTypeFullName,
    Location Location);

internal sealed record ExtractionResult(
    TypeModel? Model,
    IReadOnlyList<Diagnostic> Diagnostics,
    Location Location);
