using System.Collections.ObjectModel;

namespace BraidDB.Mapping;

internal sealed class ModelCompatibilityResult
{
    public ModelCompatibilityResult(IReadOnlyList<string> compatibleChanges, IReadOnlyList<string> incompatibleChanges)
    {
        CompatibleChanges = new ReadOnlyCollection<string>(compatibleChanges.ToArray());
        IncompatibleChanges = new ReadOnlyCollection<string>(incompatibleChanges.ToArray());
    }

    public IReadOnlyList<string> CompatibleChanges { get; }
    public IReadOnlyList<string> IncompatibleChanges { get; }
    public bool IsCompatible => IncompatibleChanges.Count == 0;
}

/// <summary>
/// Catalog-level model compatibility matrix (FR-MOD-012): additive optional properties, additional static labels,
/// new types, new non-unique indexes, and loosening constraints are compatible; key/type/endpoint/removal changes,
/// new required properties, new unique constraints, and Open-to-Closed mode changes are rejected pending an explicit
/// validated migration.
/// </summary>
internal static class ModelCompatibilityValidator
{
    public static ModelCompatibilityResult Evaluate(GraphModel existingModel, GraphModel compiledModel)
    {
        ArgumentNullException.ThrowIfNull(existingModel);
        ArgumentNullException.ThrowIfNull(compiledModel);
        return Evaluate(ModelCatalog.FromModel(existingModel), ModelCatalog.FromModel(compiledModel));
    }

    public static ModelCompatibilityResult Evaluate(ModelCatalog existing, GraphModel compiledModel)
    {
        ArgumentNullException.ThrowIfNull(compiledModel);
        return Evaluate(existing, ModelCatalog.FromModel(compiledModel));
    }

    public static ModelCompatibilityResult Evaluate(ModelCatalog existing, ModelCatalog candidate)
    {
        ArgumentNullException.ThrowIfNull(existing);
        ArgumentNullException.ThrowIfNull(candidate);

        var compatible = new List<string>();
        var incompatible = new List<string>();
        if (string.Equals(existing.Fingerprint, candidate.Fingerprint, StringComparison.Ordinal))
            return new ModelCompatibilityResult(compatible, incompatible);

        CompareSchemaMode(existing.SchemaMode, candidate.SchemaMode, compatible, incompatible);
        CompareNodes(existing, candidate, compatible, incompatible);
        CompareRelationships(existing, candidate, compatible, incompatible);
        return new ModelCompatibilityResult(compatible, incompatible);
    }

    public static void EnsureCompatible(GraphModel existingModel, GraphModel compiledModel)
    {
        ArgumentNullException.ThrowIfNull(existingModel);
        ArgumentNullException.ThrowIfNull(compiledModel);
        EnsureCompatible(ModelCatalog.FromModel(existingModel), compiledModel);
    }

    public static void EnsureCompatible(ModelCatalog existing, GraphModel compiledModel)
    {
        ArgumentNullException.ThrowIfNull(existing);
        ArgumentNullException.ThrowIfNull(compiledModel);
        var result = Evaluate(existing, compiledModel);
        if (!result.IsCompatible)
        {
            var message = "Compiled model is incompatible with the stored model catalog: " + string.Join(" ", result.IncompatibleChanges);
            throw new ModelMismatchException("BRAID-MODEL-031", message, result.IncompatibleChanges);
        }
    }

    private static void CompareSchemaMode(
        SchemaMode existing,
        SchemaMode candidate,
        List<string> compatible,
        List<string> incompatible)
    {
        if (existing == candidate) return;
        if (existing == SchemaMode.Closed && candidate == SchemaMode.Open)
        {
            compatible.Add("Schema mode loosened from Closed to Open.");
            return;
        }

        incompatible.Add("Schema mode changed from Open to Closed; explicit validation of existing undeclared data is required before enforcing a closed schema.");
    }

    private static void CompareNodes(ModelCatalog existing, ModelCatalog candidate, List<string> compatible, List<string> incompatible)
    {
        var candidateByLabel = candidate.NodeTypes.ToDictionary(node => node.Label, StringComparer.Ordinal);
        var existingLabels = new HashSet<string>(StringComparer.Ordinal);

        foreach (var existingNode in existing.NodeTypes.OrderBy(node => node.Label, StringComparer.Ordinal))
        {
            existingLabels.Add(existingNode.Label);
            if (!candidateByLabel.TryGetValue(existingNode.Label, out var candidateNode))
            {
                incompatible.Add($"Node type '{existingNode.Label}' was removed from the model.");
                continue;
            }

            CompareNodeShape(existingNode, candidateNode, compatible, incompatible);
        }

        foreach (var candidateNode in candidate.NodeTypes.OrderBy(node => node.Label, StringComparer.Ordinal))
        {
            if (!existingLabels.Contains(candidateNode.Label))
                compatible.Add($"Added node type '{candidateNode.Label}'.");
        }
    }

    private static void CompareNodeShape(CatalogNodeType existing, CatalogNodeType candidate, List<string> compatible, List<string> incompatible)
    {
        var existingExtras = existing.AdditionalLabels.ToHashSet(StringComparer.Ordinal);
        var candidateExtras = candidate.AdditionalLabels.ToHashSet(StringComparer.Ordinal);
        foreach (var removed in existingExtras.Where(label => !candidateExtras.Contains(label)).OrderBy(label => label, StringComparer.Ordinal))
            incompatible.Add($"Additional label '{removed}' on node type '{existing.Label}' was removed.");
        foreach (var added in candidateExtras.Where(label => !existingExtras.Contains(label)).OrderBy(label => label, StringComparer.Ordinal))
            compatible.Add($"Added additional label '{added}' to node type '{existing.Label}'.");

        CompareEntityProperties(
            $"node type '{existing.Label}'",
            existing.Properties,
            candidate.Properties,
            compatible,
            incompatible,
            allowNewKey: false);
        CompareIndexes(
            $"node type '{existing.Label}'",
            existing.Indexes,
            candidate.Indexes,
            compatible,
            incompatible);
    }

    private static void CompareRelationships(ModelCatalog existing, ModelCatalog candidate, List<string> compatible, List<string> incompatible)
    {
        var candidateByType = candidate.RelationshipTypes.ToDictionary(relationship => relationship.Type, StringComparer.Ordinal);
        var existingTypes = new HashSet<string>(StringComparer.Ordinal);

        foreach (var existingRelationship in existing.RelationshipTypes.OrderBy(relationship => relationship.Type, StringComparer.Ordinal))
        {
            existingTypes.Add(existingRelationship.Type);
            if (!candidateByType.TryGetValue(existingRelationship.Type, out var candidateRelationship))
            {
                incompatible.Add($"Relationship type '{existingRelationship.Type}' was removed from the model.");
                continue;
            }

            if (!string.Equals(existingRelationship.SourceLabel, candidateRelationship.SourceLabel, StringComparison.Ordinal))
            {
                incompatible.Add($"Relationship type '{existingRelationship.Type}' source endpoint changed from '{existingRelationship.SourceLabel}' to '{candidateRelationship.SourceLabel}'.");
            }

            if (!string.Equals(existingRelationship.TargetLabel, candidateRelationship.TargetLabel, StringComparison.Ordinal))
            {
                incompatible.Add($"Relationship type '{existingRelationship.Type}' target endpoint changed from '{existingRelationship.TargetLabel}' to '{candidateRelationship.TargetLabel}'.");
            }

            CompareEntityProperties(
                $"relationship type '{existingRelationship.Type}'",
                existingRelationship.Properties,
                candidateRelationship.Properties,
                compatible,
                incompatible,
                allowNewKey: false);
            CompareIndexes(
                $"relationship type '{existingRelationship.Type}'",
                existingRelationship.Indexes,
                candidateRelationship.Indexes,
                compatible,
                incompatible);
        }

        foreach (var candidateRelationship in candidate.RelationshipTypes.OrderBy(relationship => relationship.Type, StringComparer.Ordinal))
        {
            if (!existingTypes.Contains(candidateRelationship.Type))
                compatible.Add($"Added relationship type '{candidateRelationship.Type}'.");
        }
    }

    private static void CompareEntityProperties(
        string owner,
        IReadOnlyList<CatalogProperty> existingProperties,
        IReadOnlyList<CatalogProperty> candidateProperties,
        List<string> compatible,
        List<string> incompatible,
        bool allowNewKey)
    {
        var existingByName = existingProperties.ToDictionary(property => property.Name, StringComparer.Ordinal);
        var candidateByName = candidateProperties.ToDictionary(property => property.Name, StringComparer.Ordinal);

        foreach (var existing in existingProperties.OrderBy(property => property.Name, StringComparer.Ordinal))
        {
            if (!candidateByName.TryGetValue(existing.Name, out var candidate))
            {
                incompatible.Add(existing.IsKey
                    ? $"Key property '{existing.Name}' on {owner} was removed."
                    : $"Mapped property '{existing.Name}' on {owner} was removed.");
                continue;
            }

            if (!string.Equals(existing.TypeDisplay, candidate.TypeDisplay, StringComparison.Ordinal))
            {
                incompatible.Add(existing.IsKey
                    ? $"Key property '{existing.Name}' on {owner} changed type from {existing.TypeDisplay} to {candidate.TypeDisplay}."
                    : $"Property '{existing.Name}' on {owner} changed type from {existing.TypeDisplay} to {candidate.TypeDisplay}.");
                continue;
            }

            if (existing.IsKey != candidate.IsKey)
            {
                incompatible.Add(candidate.IsKey
                    ? $"Property '{existing.Name}' on {owner} became the external key; existing data requires backfill."
                    : $"Property '{existing.Name}' on {owner} is no longer the external key.");
                continue;
            }

            if (!existing.Required && candidate.Required)
                incompatible.Add($"Property '{existing.Name}' on {owner} became required; existing data must be validated before enforcing the constraint.");
            else if (existing.Required && !candidate.Required)
                compatible.Add($"Property '{existing.Name}' on {owner} is no longer required.");

            if (!existing.Unique && candidate.Unique)
                incompatible.Add($"Property '{existing.Name}' on {owner} became unique; existing data must be validated before enforcing the constraint.");
            else if (existing.Unique && !candidate.Unique)
                compatible.Add($"Property '{existing.Name}' on {owner} is no longer unique.");

            if (!existing.Indexed && candidate.Indexed)
                compatible.Add($"Added index on property '{existing.Name}' of {owner}.");
            else if (existing.Indexed && !candidate.Indexed)
                compatible.Add($"Removed single-property index on '{existing.Name}' of {owner}.");
        }

        foreach (var candidate in candidateProperties.OrderBy(property => property.Name, StringComparer.Ordinal))
        {
            if (existingByName.ContainsKey(candidate.Name)) continue;
            if (candidate.IsKey)
            {
                if (!allowNewKey)
                    incompatible.Add($"New external key property '{candidate.Name}' on {owner} requires existing data to be backfilled.");
                continue;
            }

            if (candidate.Required)
            {
                incompatible.Add($"New property '{candidate.Name}' on {owner} is required; additive properties must be optional/nullable unless existing data is backfilled.");
                continue;
            }

            if (candidate.Unique)
            {
                incompatible.Add($"New property '{candidate.Name}' on {owner} declares a unique constraint; existing data must be validated before enforcing it.");
                continue;
            }

            compatible.Add($"Added optional property '{candidate.Name}' ({candidate.TypeDisplay}) to {owner}.");
        }
    }

    private static void CompareIndexes(
        string owner,
        IReadOnlyList<CatalogIndex> existingIndexes,
        IReadOnlyList<CatalogIndex> candidateIndexes,
        List<string> compatible,
        List<string> incompatible)
    {
        var existingByName = existingIndexes.ToDictionary(index => index.Name, StringComparer.Ordinal);
        var candidateByName = candidateIndexes.ToDictionary(index => index.Name, StringComparer.Ordinal);

        foreach (var existing in existingIndexes.OrderBy(index => index.Name, StringComparer.Ordinal))
        {
            if (!candidateByName.TryGetValue(existing.Name, out var candidate))
            {
                compatible.Add(existing.Unique
                    ? $"Removed composite unique constraint '{existing.Name}' from {owner}."
                    : $"Removed composite index '{existing.Name}' from {owner}.");
                continue;
            }

            var sameShape = existing.Unique == candidate.Unique && existing.PropertyNames.SequenceEqual(candidate.PropertyNames, StringComparer.Ordinal);
            if (sameShape) continue;

            if (existing.Unique && !candidate.Unique)
                compatible.Add($"Composite unique constraint '{existing.Name}' on {owner} became a non-unique index.");
            else if (!existing.Unique && candidate.Unique)
                incompatible.Add($"Composite index '{existing.Name}' on {owner} became a unique constraint; existing data must be validated before enforcing it.");
            else
                incompatible.Add($"Composite index '{existing.Name}' on {owner} changed its property list.");
        }

        foreach (var candidate in candidateIndexes.OrderBy(index => index.Name, StringComparer.Ordinal))
        {
            if (existingByName.ContainsKey(candidate.Name)) continue;
            if (candidate.Unique)
                incompatible.Add($"New composite unique constraint '{candidate.Name}' on {owner} requires existing data to be validated before enforcing it.");
            else
                compatible.Add($"Added composite index '{candidate.Name}' on {owner}.");
        }
    }
}
