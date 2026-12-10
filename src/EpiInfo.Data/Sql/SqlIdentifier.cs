namespace EpiInfo.Data.Sql;

/// <summary>
/// The one rule for writing SQL Server identifiers into statement text. Every schema, table and column
/// name resolved from metadata or catalog rows is written through this class. Fixed SQL over the metadata
/// and system catalog tables keeps its static identifiers, and a schema name used as a value, such as the
/// argument of <c>SCHEMA_ID</c>, is bound as a typed parameter like any other value.
/// </summary>
/// <remarks>
/// <para>
/// Names passed here are trusted spellings: catalog spellings chosen by physical-schema resolution from metadata and
/// catalog rows read for the current request, or fixed or generated identifiers of this project such as result aliases.
/// They are never caller-supplied text. This class decides how a name is written, never which name is used.
/// </para>
/// <para>
/// It is not a sanitiser for values: every value reaches SQL Server as a typed parameter
/// bound by <c>DbParameters</c>, never as statement text.
/// </para>
/// <para>
/// Unlike the legacy driver, which skipped the opening bracket when a name already started with <c>[</c>,
/// skipped the closing one when it already ended with <c>]</c>, and never doubled an embedded <c>]</c>,
/// every part is always wrapped and every <c>]</c> is doubled, so a name such as <c>Weird]Name</c> cannot
/// end the identifier early.
/// </para>
/// </remarks>
internal static class SqlIdentifier
{
    /// <summary>The schema that holds every metadata, code and data table of an Epi Info project.</summary>
    internal const string Schema = "dbo";

    /// <summary>
    /// Writes one identifier part in brackets, doubling each embedded <c>]</c>:
    /// <c>Select</c> becomes <c>[Select]</c>, <c>Weird]Name</c> becomes <c>[Weird]]Name]</c>, and
    /// <c>[a</c> becomes <c>[[a]</c>.
    /// </summary>
    /// <param name="part">
    /// A resolved catalog spelling or a fixed or generated identifier, used exactly as given: neither trimmed nor re-cased.
    /// </param>
    /// <returns>The bracket-quoted identifier part.</returns>
    /// <exception cref="ArgumentException"><paramref name="part"/> is null or empty.</exception>
    internal static string Quote(string part)
    {
        if (string.IsNullOrEmpty(part))
        {
            throw new ArgumentException("An identifier part must not be empty.", nameof(part));
        }

        return "[" + part.Replace("]", "]]", StringComparison.Ordinal) + "]";
    }

    /// <summary>Writes a schema-qualified name, each part quoted by <see cref="Quote"/>: <c>[dbo].[CaseReport1]</c>.</summary>
    /// <param name="schema">The schema name.</param>
    /// <param name="name">The object name in its catalog spelling.</param>
    /// <returns>The two quoted parts joined by a dot.</returns>
    /// <exception cref="ArgumentException"><paramref name="schema"/> or <paramref name="name"/> is null or empty.</exception>
    internal static string Qualified(string schema, string name) => Quote(schema) + "." + Quote(name);

    /// <summary>Writes a table of the <see cref="Schema"/> schema: <c>CaseReport1</c> becomes <c>[dbo].[CaseReport1]</c>.</summary>
    /// <param name="name">The table name in its catalog spelling.</param>
    /// <returns>The schema-qualified, quoted table name.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is null or empty.</exception>
    internal static string Table(string name) => Qualified(Schema, name);
}
