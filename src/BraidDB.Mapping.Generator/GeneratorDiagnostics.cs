using Microsoft.CodeAnalysis;

namespace BraidDB.Mapping.Generator;

internal static class GeneratorDiagnostics
{
    private const string Category = "BraidDB.Mapping";

    public static readonly DiagnosticDescriptor MissingKey = Create(
        "BRAIDGEN001", DiagnosticSeverity.Error,
        "Node type '{0}' must declare exactly one key property using [GraphId]");

    public static readonly DiagnosticDescriptor MultipleKeys = Create(
        "BRAIDGEN002", DiagnosticSeverity.Error,
        "Type '{0}' declares more than one [GraphId] property; at most one is allowed");

    public static readonly DiagnosticDescriptor UnsupportedPropertyType = Create(
        "BRAIDGEN003", DiagnosticSeverity.Error,
        "Property '{0}.{1}' has unsupported mapped type '{2}'");

    public static readonly DiagnosticDescriptor InvalidKeyType = Create(
        "BRAIDGEN004", DiagnosticSeverity.Error,
        "Key property '{0}.{1}' must be a non-nullable Guid, string, int, or long");

    public static readonly DiagnosticDescriptor DuplicateGraphProperty = Create(
        "BRAIDGEN005", DiagnosticSeverity.Error,
        "Type '{0}' maps graph property '{1}' more than once");

    public static readonly DiagnosticDescriptor GetterOnlyIgnored = Create(
        "BRAIDGEN006", DiagnosticSeverity.Warning,
        "Getter-only property '{0}.{1}' is not bound to a constructor parameter and will be ignored; mark it [GraphIgnore] or bind it to a constructor parameter");

    public static readonly DiagnosticDescriptor DuplicateModelName = Create(
        "BRAIDGEN007", DiagnosticSeverity.Error,
        "Node label or relationship type '{0}' is declared more than once across mapped types");

    public static readonly DiagnosticDescriptor InvalidRelationshipInterface = Create(
        "BRAIDGEN008", DiagnosticSeverity.Error,
        "Relationship type '{0}' must implement IRelationship<TFrom,TTo> exactly once: {1}");

    public static readonly DiagnosticDescriptor IndexedList = Create(
        "BRAIDGEN009", DiagnosticSeverity.Error,
        "List property '{0}.{1}' cannot be indexed or unique");

    public static readonly DiagnosticDescriptor HydrationConstructor = Create(
        "BRAIDGEN010", DiagnosticSeverity.Error,
        "Type '{0}' cannot be hydrated without runtime reflection: {1}");

    public static readonly DiagnosticDescriptor InvalidTypeDeclaration = Create(
        "BRAIDGEN011", DiagnosticSeverity.Error,
        "Type '{0}' must be a non-generic class or record");

    public static readonly DiagnosticDescriptor InaccessibleType = Create(
        "BRAIDGEN012", DiagnosticSeverity.Error,
        "Type '{0}' must be public or internal and must not be nested in a private or protected type");

    public static readonly DiagnosticDescriptor RelationshipEndpoint = Create(
        "BRAIDGEN013", DiagnosticSeverity.Error,
        "Relationship type '{0}' endpoint '{1}' must be a valid mapped [GraphNode] type in this assembly");

    public static readonly DiagnosticDescriptor InvalidAttributeArgument = Create(
        "BRAIDGEN014", DiagnosticSeverity.Error,
        "Invalid mapping attribute on '{0}': {1}");

    private static DiagnosticDescriptor Create(string id, DiagnosticSeverity severity, string message)
        => new(id, id, message, Category, severity, isEnabledByDefault: true);
}
