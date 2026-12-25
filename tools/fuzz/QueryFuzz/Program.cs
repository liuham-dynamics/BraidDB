using BraidDB;
using BraidDB.Query;

// Deterministic parser/binder/executor fuzz smoke target. Each mutation is parsed and (when not rejected by
// read-only checks) executed with tight limits against an immutable in-memory read snapshot; only BraidDB/query
// exceptions or cancellation are accepted outcomes. Any other exception is a crash and returns non-zero.
var seeds = new[]
{
    "MATCH (p:Person {name: $name}) WHERE p.age >= 18 RETURN p.name AS name ORDER BY name LIMIT 10",
    "MATCH (a:Person)-[:KNOWS]->(b:Person) OPTIONAL MATCH (b)-[:WORKS_AT]->(c:Company) RETURN a, b, c",
    "MATCH ANY SHORTEST p = (a:Person {name: 'A'})-[:KNOWS*]->(b:Person {name: 'B'}) RETURN p, path_length(p) AS len",
    "MATCH (a)-[:KNOWS*1..3 WALK]->(b) WHERE a.name STARTS WITH 'A' RETURN count(*) AS c",
    "MATCH (p:Person) RETURN p.active AS active, count(*) AS n, collect(p.name) AS names ORDER BY active DESC LIMIT 5",
    "OPTIONAL { MATCH (p:Person) WHERE p.age IS NULL RETURN p } RETURN DISTINCT p.name AS name",
    "INSERT (p:Person {id: $id, name: $name}) RETURN p",
    "MATCH (p:Person) SET p.age = 31, p:VIP REMOVE p.email RETURN labels(p) AS labels",
    "MATCH (p:Person) DETACH DELETE p",
    "MATCH p = (a:Person)-[:KNOWS{2}]->(b) RETURN CASE WHEN size(vertices(p)) > 2 THEN 'long' ELSE 'short' END AS kind",
    "MATCH (a)-[r:KNOWS WHERE r.since >= 2010]->(b) RETURN coalesce(a.name, 'unknown') AS name, r.since",
    "MATCH (p:Person) WHERE p.name IN $names AND NOT p.active RETURN count(DISTINCT p.age) AS ages"
};
var alphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789 ()[]{}:,.$*+-/%<>|=!?;'\"\n\t";
var random = new Random(20261220);
var budget = args.Length > 0 && int.TryParse(args[0], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed) && parsed > 0 ? parsed : 5000;
var options = new QueryExecutionOptions
{
    MaxQueryLength = 2048,
    MaxTokens = 512,
    MaxAstDepth = 32,
    MaxPatterns = 16,
    MaxRows = 100,
    MaxExpansionDepth = 4,
    MaxPathResults = 10,
    Timeout = TimeSpan.FromMilliseconds(100)
};
await using var db = await BraidDatabase.CreateInMemoryAsync(new BraidOptions());
await using var read = await db.BeginReadAsync();
var executions = 0;
try
{
    foreach (var seed in seeds)
    {
        _ = await ExecuteAllowFailureAsync(seed, options);
        executions++;
        var perSeed = budget / seeds.Length;
        for (var i = 0; i < perSeed; i++)
        {
            var mutated = Mutate(seed, random, alphabet);
            _ = await ExecuteAllowFailureAsync(mutated, options);
            executions++;
            if (executions >= budget) break;
        }

        if (executions >= budget) break;
    }

    Console.WriteLine($"QueryFuzz smoke OK: seeds={seeds.Length} executions={executions} budget={budget}");
    return 0;
}
catch (Exception ex) when (ex is not OutOfMemoryException)
{
    Console.Error.WriteLine($"QueryFuzz FAILED after {executions} executions: {ex.GetType().Name}: {ex.Message}");
    return 1;
}

async Task<string> ExecuteAllowFailureAsync(string query, QueryExecutionOptions executionOptions)
{
    try
    {
        var result = await read.QueryAsync(query, executionOptions);
        return result.Columns.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }
    catch (BraidException)
    {
        return "braid-error";
    }
    catch (OperationCanceledException)
    {
        return "cancelled";
    }
}

static string Mutate(string source, Random rng, string alphabet)
{
    var text = source;
    var operations = rng.Next(1, 4);
    for (var i = 0; i < operations; i++)
    {
        if (text.Length == 0)
        {
            text = alphabet[rng.Next(alphabet.Length)].ToString();
            continue;
        }

        var position = rng.Next(text.Length);
        switch (rng.Next(5))
        {
            case 0:
                text = text.Remove(position, 1);
                break;
            case 1:
                text = text.Insert(position, alphabet[rng.Next(alphabet.Length)].ToString());
                break;
            case 2:
                text = text[..position] + alphabet[rng.Next(alphabet.Length)] + text[(position + 1)..];
                break;
            case 3:
                text = text[..position];
                break;
            default:
                text = text.Insert(position, "(");
                break;
        }

        if (text.Length > 2048) text = text[..2048];
    }

    return text;
}
