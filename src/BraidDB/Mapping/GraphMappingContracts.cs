using BraidDB.Values;

namespace BraidDB.Mapping;

/// <summary>Receives mapped graph property values while extracting a POCO entity. Implementation is supplied by the engine.</summary>
public interface IGraphPropertyWriter
{
    /// <summary>Writes one property value. Absent/null properties are not written.</summary>
    /// <param name="name">Graph property name (already mapped from the CLR property name).</param>
    /// <param name="value">Typed graph value.</param>
    void Write(string name, GraphValue value);
}

/// <summary>Supplies mapped graph property values while hydrating a POCO entity. Implementation is supplied by the engine.</summary>
public interface IGraphPropertyReader
{
    /// <summary>Attempts to read one graph property value by graph property name.</summary>
    /// <param name="name">Graph property name.</param>
    /// <param name="value">The stored value when present.</param>
    /// <returns><see langword="true"/> when the property exists; otherwise <see langword="false"/>.</returns>
    bool TryRead(string name, out GraphValue value);
}

/// <summary>
/// AOT-safe, reflection-free entity mapper implemented by generated code: converts between a POCO and graph
/// property values using the mapped graph property names.
/// </summary>
/// <typeparam name="T">Mapped node or relationship POCO type.</typeparam>
public interface IGraphEntityMapper<T>
    where T : class
{
    /// <summary>Extracts declared mapped properties from <paramref name="entity"/> into <paramref name="writer"/>.</summary>
    /// <param name="entity">The POCO entity to extract.</param>
    /// <param name="writer">Receives present property values.</param>
    void WriteProperties(T entity, IGraphPropertyWriter writer);

    /// <summary>Creates and hydrates a POCO entity from <paramref name="reader"/>.</summary>
    /// <param name="reader">Supplies present property values; absent properties use null/default per the type rules.</param>
    /// <returns>The hydrated entity.</returns>
    T ReadProperties(IGraphPropertyReader reader);
}
