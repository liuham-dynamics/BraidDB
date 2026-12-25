using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace BraidDB.Mapping.Generator;

/// <summary>
/// Incremental source generator that emits AOT-safe POCO mapping metadata, graph model registration, and
/// reflection-free extraction/hydration mappers for types marked with BraidDB mapping attributes.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class BraidModelGenerator : IIncrementalGenerator
{
    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var nodes = context.SyntaxProvider.ForAttributeWithMetadataName(
            "BraidDB.GraphNodeAttribute",
            static (node, _) => node is TypeDeclarationSyntax,
            static (attributeContext, cancellationToken) => ModelExtractor.ExtractNode(attributeContext, cancellationToken));

        var relationships = context.SyntaxProvider.ForAttributeWithMetadataName(
            "BraidDB.GraphRelationshipAttribute",
            static (node, _) => node is TypeDeclarationSyntax,
            static (attributeContext, cancellationToken) => ModelExtractor.ExtractRelationship(attributeContext, cancellationToken));

        var combined = nodes.Collect().Combine(relationships.Collect());
        context.RegisterSourceOutput(
            combined,
            static (productionContext, pair) => CodeEmitter.Emit(productionContext, pair.Left, pair.Right));
    }
}
