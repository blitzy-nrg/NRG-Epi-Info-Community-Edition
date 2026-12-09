#:package Microsoft.Data.SqlClient@5.2.3
#:package Dapper@2.1.100
#:property PublishAot=false

// Read-only SQL row probe for the browser smoke test and the latency report, which run it from web/ as
//   dotnet run e2e/support/sql-probe.cs -- --identity
//   dotnet run e2e/support/sql-probe.cs -- <table> <globalRecordId>
// and read the last non-empty stdout line, because dotnet run may print build output first.
//
// --identity prints DB_NAME() and exits 0 only for EpiRehearsal with exactly one metaViews row for each of
// CaseReport and FoodHistory.
// <table> <globalRecordId> prints the row of one allowlisted data table as a single-line JSON object, or null.
//
// Exit codes: 0 success, 1 usage or configuration, 2 server unreachable or login refused, 3 wrong database
// or rehearsal metadata not loaded, 4 query or unexpected failure.
//
// The connection string is read only from ConnectionStrings__EpiInfo, and its data source is the only part ever
// printed. Exception messages are never printed: a SqlException message can quote values or object names.
//
// PublishAot=false: file-based apps default to native AOT, whose trim and AOT analyzers warn on Dapper's reflection.

using System.Data;
using System.Globalization;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;

const string Usage =
    "Usage: dotnet run e2e/support/sql-probe.cs -- --identity | "
    + "<CaseReport|CaseReport1|FoodHistory|FoodHistory2|FoodHistory3> <globalRecordId>";
const string ExpectedDatabase = "EpiRehearsal";
const int CommandTimeoutSeconds = 30;

// GlobalRecordId is nvarchar(255) in every base and page table.
const int GlobalRecordIdMaxLength = 255;

// The only tables the probe reads. SQL text is built from these entries, never from the raw argument.
string[] allowedTables = ["CaseReport", "CaseReport1", "FoodHistory", "FoodHistory2", "FoodHistory3"];

// Arguments are checked before any connection is opened, so a usage error never needs a database.
var identityMode = args.Length == 1 && string.Equals(args[0], "--identity", StringComparison.Ordinal);
string? table = null;
string? globalRecordId = null;
if (!identityMode && args.Length == 2 && args[1].Length is > 0 and <= GlobalRecordIdMaxLength)
{
    table = Array.Find(allowedTables, candidate => string.Equals(candidate, args[0], StringComparison.Ordinal));
    globalRecordId = args[1];
}

if (!identityMode && (table is null || globalRecordId is null))
{
    Console.Error.WriteLine(Usage);
    return 1;
}

var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__EpiInfo");
if (string.IsNullOrWhiteSpace(connectionString))
{
    Console.Error.WriteLine("ConnectionStrings__EpiInfo is not set.");
    return 1;
}

// The builder drops keys with empty values, so a string such as "garbage=" parses to nothing; without a data
// source there is no server to name in SQL_HOST, and it is rejected like a string that does not parse.
SqlConnectionStringBuilder? builder;
try
{
    builder = new SqlConnectionStringBuilder(connectionString);
}
catch (Exception)
{
    builder = null;
}

if (builder is null || string.IsNullOrWhiteSpace(builder.DataSource))
{
    Console.Error.WriteLine("ConnectionStrings__EpiInfo is not a valid SQL Server connection string.");
    return 1;
}

var dataSource = builder.DataSource;

try
{
    await using var connection = new SqlConnection(builder.ConnectionString);
    try
    {
        await connection.OpenAsync();
    }
    catch (SqlException e)
    {
        Console.Error.WriteLine(
            $"SQL Server at SQL_HOST={dataSource} is unreachable or refused the login (SqlException {e.Number})");
        return 2;
    }
    catch (TimeoutException)
    {
        Console.Error.WriteLine($"SQL Server at SQL_HOST={dataSource} is unreachable (timeout)");
        return 2;
    }

    if (identityMode)
    {
        return await PrintIdentityAsync(connection);
    }

    return await PrintRowAsync(connection, table!, globalRecordId!);
}
catch (Exception e)
{
    Console.Error.WriteLine($"Probe failed ({e.GetType().Name})");
    return 4;
}

static async Task<int> PrintIdentityAsync(SqlConnection connection)
{
    string? name;
    try
    {
        name = await connection.ExecuteScalarAsync<string?>(
            new CommandDefinition("SELECT DB_NAME()", commandTimeout: CommandTimeoutSeconds));
    }
    catch (SqlException e)
    {
        Console.Error.WriteLine($"Query failed (SqlException {e.Number})");
        return 4;
    }

    Console.Out.WriteLine(name ?? string.Empty);
    Console.Out.Flush();
    if (!string.Equals(name, ExpectedDatabase, StringComparison.Ordinal))
    {
        return 3;
    }

    string[] seededForms = ["CaseReport", "FoodHistory"];
    IEnumerable<string> names;
    try
    {
        names = await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT [Name] FROM [dbo].[metaViews] WHERE [Name] IN @names",
            new { names = seededForms }, commandTimeout: CommandTimeoutSeconds));
    }
    catch (SqlException e) when (e.Number == 208)
    {
        Console.Error.WriteLine($"{ExpectedDatabase} is not loaded: metaViews is missing (SqlException {e.Number})");
        return 3;
    }
    catch (SqlException e)
    {
        Console.Error.WriteLine($"Query failed (SqlException {e.Number})");
        return 4;
    }

    foreach (var form in seededForms)
    {
        var count = names.Count(candidate => string.Equals(candidate, form, StringComparison.OrdinalIgnoreCase));
        if (count == 0)
        {
            Console.Error.WriteLine($"{ExpectedDatabase} is not loaded: metaViews lacks {form}");
            return 3;
        }
        if (count > 1)
        {
            Console.Error.WriteLine($"{ExpectedDatabase} is not loaded: metaViews holds {form} more than once");
            return 3;
        }
    }

    return 0;
}

static async Task<int> PrintRowAsync(SqlConnection connection, string table, string globalRecordId)
{
    var parameters = new DynamicParameters();
    parameters.Add("id", globalRecordId, DbType.String, size: GlobalRecordIdMaxLength);
    var sql = $"SELECT * FROM [dbo].[{table}] WHERE [GlobalRecordId] = @id";

    object? result;
    try
    {
        result = await connection.QueryFirstOrDefaultAsync(
            new CommandDefinition(sql, parameters, commandTimeout: CommandTimeoutSeconds));
    }
    catch (SqlException e)
    {
        Console.Error.WriteLine($"Query failed (SqlException {e.Number})");
        return 4;
    }

    // A Dapper row is an IDictionary<string, object> that keeps the catalog's column order and spelling.
    var row = result switch
    {
        null => null,
        IDictionary<string, object?> columns => columns,
        _ => throw new InvalidOperationException("Unexpected row shape."),
    };

    // Utf8JsonWriter is reflection-free; stdout carries nothing but this one line in row mode.
    await using var stdout = Console.OpenStandardOutput();
    using (var writer = new Utf8JsonWriter(stdout))
    {
        if (row is null)
        {
            writer.WriteNullValue();
        }
        else
        {
            writer.WriteStartObject();
            foreach (var (column, value) in row)
            {
                writer.WritePropertyName(column);
                WriteValue(writer, value);
            }

            writer.WriteEndObject();
        }

        writer.Flush();
    }

    stdout.Write("\n"u8);
    stdout.Flush();
    return 0;
}

static void WriteValue(Utf8JsonWriter writer, object? value)
{
    switch (value)
    {
        case null or DBNull:
            writer.WriteNullValue();
            break;
        case bool flag:
            writer.WriteBooleanValue(flag);
            break;
        case byte number:
            writer.WriteNumberValue((int)number);
            break;
        case short number:
            writer.WriteNumberValue((int)number);
            break;
        case int number:
            writer.WriteNumberValue(number);
            break;
        case long number:
            writer.WriteNumberValue(number);
            break;
        case double number:
            writer.WriteNumberValue(number);
            break;
        case float number:
            writer.WriteNumberValue(number);
            break;
        case decimal number:
            writer.WriteNumberValue(number);
            break;
        case DateTime moment:
            writer.WriteStringValue(moment.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture));
            break;
        case Guid guid:
            writer.WriteStringValue(guid.ToString());
            break;
        case string text:
            writer.WriteStringValue(text);
            break;
        default:
            writer.WriteStringValue(Convert.ToString(value, CultureInfo.InvariantCulture));
            break;
    }
}
