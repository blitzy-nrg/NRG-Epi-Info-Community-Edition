using System.Globalization;
using System.Net;
using System.Text.Json;
using EpiInfo.Api.Errors;
using EpiInfo.Api.Http;
using EpiInfo.Api.Services;
using EpiInfo.Api.Tests.Infrastructure;
using EpiInfo.CheckCode;
using EpiInfo.Data;
using EpiInfo.Data.Metadata;
using EpiInfo.Data.Permissions;
using EpiInfo.Domain;
using EpiInfo.Domain.Contracts;
using EpiInfo.Domain.Permissions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace EpiInfo.Api.Tests.Contract;

/// <summary>
/// The permission contract over the in-memory store: a write the database login may not make is 403
/// <c>permission_denied</c> with nothing written, whatever the record's state; the check comes after the request
/// shape and form resolution and before every other step; the insert and update permissions are independent; and
/// <c>GET /api/forms/{viewId}</c> reports both. No test needs a database.
/// </summary>
/// <remarks>
/// Each HTTP contract test starts its own <see cref="FakeDataStore"/> over form 904, its own
/// <see cref="FakeFormPermissions"/> and its own <see cref="ApiHost"/>, so the call logs start empty.
/// The permissions know only form 904 and fail any other id with <c>FormNotFoundException</c>, as the SQL Server
/// permission reader does.
/// </remarks>
public sealed class PermissionContractTests
{
    private const int ViewId = FakeForms.RecordsViewId;
    private const int UnknownViewId = 99999;

    // A value every field rule accepts, so a body that carries it fails only on the permission.
    private const string WrittenName = "permission-check";

    private static readonly string ValidValues = $$$"""{"values":{"{{{FakeForms.Name}}}":"{{{WrittenName}}}"}}""";

    // ---------------------------------------------------------------- denied writes: 403, nothing written

    [Fact]
    public async Task A_create_without_insert_permission_is_permission_denied_and_writes_nothing()
    {
        // Update permission is granted, so only the insert permission can decide the outcome.
        await using var fixture = await PermissionHost.StartAsync(canInsert: false, canUpdate: true);
        var before = fixture.Snapshot();

        using var response = await fixture.SendAsync(HttpMethod.Post, RecordsPath(ViewId), ValidValues);

        await AssertDeniedAsync(fixture, response, before);
    }

    public static TheoryData<string, string> DeniedUpdateCases()
    {
        var data = new TheoryData<string, string>();
        foreach (var method in new[] { "PUT", "DELETE" })
        {
            foreach (var target in new[] { "active", "deleted", "unknown" })
            {
                data.Add(method, target);
            }
        }

        return data;
    }

    // An already-deleted record would otherwise be 409 (PUT) or 204 (DELETE), and an unknown id 404: the
    // permission decides first, whatever the record's state.
    [Theory]
    [MemberData(nameof(DeniedUpdateCases))]
    public async Task An_update_or_delete_without_update_permission_is_permission_denied_whatever_the_record_state(
        string method, string target)
    {
        // Insert permission is granted, so only the update permission can decide the outcome.
        await using var fixture = await PermissionHost.StartAsync(canInsert: true, canUpdate: false);
        var before = fixture.Snapshot();
        var path = RecordPath(ViewId, fixture.RecordIdOf(target));

        using var response = method == "PUT"
            ? await fixture.SendAsync(HttpMethod.Put, path, ValidValues)
            : await fixture.SendAsync(HttpMethod.Delete, path);

        await AssertDeniedAsync(fixture, response, before);
    }

    // The permission check runs before validation, so a body the validator would reject is still 403.
    public static TheoryData<string, string> DeniedInvalidBodyCases() => new()
    {
        { "POST", """{"values":{"NotAField":"x"}}""" },
        { "POST", """{"values":{}}""" },
        { "POST", $$$"""{"values":{"{{{FakeForms.Score}}}":"not a number"}}""" },
        { "PUT", """{"values":{"NotAField":"x"}}""" },
        { "PUT", $$$"""{"values":{"{{{FakeForms.Score}}}":"not a number"}}""" },
    };

    [Theory]
    [MemberData(nameof(DeniedInvalidBodyCases))]
    public async Task The_permission_check_precedes_field_validation(string method, string body)
    {
        await using var fixture = await PermissionHost.StartAsync(canInsert: false, canUpdate: false);
        var before = fixture.Snapshot();

        using var response = method == "POST"
            ? await fixture.SendAsync(HttpMethod.Post, RecordsPath(ViewId), body)
            : await fixture.SendAsync(HttpMethod.Put, RecordPath(ViewId, fixture.RecordIdOf("active")), body);

        await AssertDeniedAsync(fixture, response, before);
    }

    // ---------------------------------------------------------------- order: request shape, then form, then permission

    public static TheoryData<string, string, string, string> MalformedBodyCases()
    {
        var data = new TheoryData<string, string, string, string>();
        foreach (var method in new[] { "POST", "PUT" })
        {
            data.Add(method, "{", "body", JsonBodyReader.MalformedBodyMessage);
            data.Add(method, """{"values":[]}""", "values", RequestShape.ValuesNotObjectMessage);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(MalformedBodyCases))]
    public async Task The_request_shape_is_checked_before_the_permission(
        string method, string body, string key, string message)
    {
        await using var fixture = await PermissionHost.StartAsync(canInsert: false, canUpdate: false);
        var before = fixture.Snapshot();

        using var response = method == "POST"
            ? await fixture.SendAsync(HttpMethod.Post, RecordsPath(ViewId), body)
            : await fixture.SendAsync(HttpMethod.Put, RecordPath(ViewId, fixture.RecordIdOf("active")), body);

        var problem = await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, ProblemCodes.BadRequest);
        ProblemAssert.AssertErrors(problem, (key, [message]));

        // The body is rejected before the service runs: neither the store nor the permissions were asked.
        Assert.Empty(fixture.Store.Calls);
        Assert.Empty(fixture.Permissions.Calls);
        Assert.Equal(before, fixture.Snapshot());
    }

    public static TheoryData<string, string> UnknownFormCases()
    {
        var data = new TheoryData<string, string>();
        foreach (var method in new[] { "POST", "PUT", "DELETE" })
        {
            foreach (var viewId in new[] { UnknownViewId.ToString(CultureInfo.InvariantCulture), "abc" })
            {
                data.Add(method, viewId);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(UnknownFormCases))]
    public async Task An_unknown_form_is_form_not_found_before_the_permission_decides(string method, string viewId)
    {
        await using var fixture = await PermissionHost.StartAsync(canInsert: false, canUpdate: false);
        var before = fixture.Snapshot();
        var recordPath = $"/api/forms/{viewId}/records/{Uri.EscapeDataString(fixture.RecordIdOf("active"))}";

        using var response = method switch
        {
            "POST" => await fixture.SendAsync(HttpMethod.Post, $"/api/forms/{viewId}/records", ValidValues),
            "PUT" => await fixture.SendAsync(HttpMethod.Put, recordPath, ValidValues),
            _ => await fixture.SendAsync(HttpMethod.Delete, recordPath),
        };

        await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status404NotFound, ProblemCodes.FormNotFound);
        Assert.Empty(fixture.Store.WriteCalls);
        Assert.DoesNotContain(fixture.Store.Calls, call => IsRecordRead(call.Method));
        Assert.Equal(before, fixture.Snapshot());

        // No permission read ever concerned form 904, and a non-integer id reaches neither seam.
        Assert.DoesNotContain(ViewId, fixture.Permissions.Calls);
        if (viewId == "abc")
        {
            Assert.Empty(fixture.Store.Calls);
            Assert.Empty(fixture.Permissions.Calls);
        }
    }

    // ---------------------------------------------------------------- the two permissions are independent

    [Fact]
    public async Task Update_permission_alone_allows_update_and_delete()
    {
        await using var fixture = await PermissionHost.StartAsync(canInsert: false, canUpdate: true);
        var active = fixture.Store.Records(ViewId).Where(record => record.RecStatus == 1).ToArray();
        Assert.True(active.Length >= 2, "Form 904 must hold two active records for this case.");
        var updated = active[0];
        var deleted = active[1];

        using var put = await fixture.SendAsync(HttpMethod.Put, RecordPath(ViewId, updated.GlobalRecordId), ValidValues);

        var record = await ReadJsonAsync(put, HttpStatusCode.OK);
        Assert.Equal(updated.GlobalRecordId, record.GetProperty("globalRecordId").GetString());
        Assert.Equal(1, record.GetProperty("recStatus").GetInt32());
        Assert.Equal(WrittenName, record.GetProperty("values").GetProperty(FakeForms.Name).GetString());

        using var delete = await fixture.SendAsync(HttpMethod.Delete, RecordPath(ViewId, deleted.GlobalRecordId));

        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
        Assert.Empty(await delete.Content.ReadAsByteArrayAsync());

        var after = fixture.Store.Records(ViewId);
        Assert.Equal(WrittenName, after.Single(r => r.GlobalRecordId == updated.GlobalRecordId).Values[FakeForms.Name]);
        Assert.Equal(0, after.Single(r => r.GlobalRecordId == deleted.GlobalRecordId).RecStatus);
        Assert.Equal(
            new[] { nameof(IDataStore.UpdateRecordAsync), nameof(IDataStore.SoftDeleteRecordAsync) },
            fixture.Store.WriteCalls.Select(call => call.Method).ToArray());
        Assert.Equal(new[] { ViewId, ViewId }, fixture.Permissions.Calls);
    }

    [Fact]
    public async Task Insert_permission_alone_allows_create()
    {
        await using var fixture = await PermissionHost.StartAsync(canInsert: true, canUpdate: false);
        var countBefore = fixture.Store.Records(ViewId).Count;

        using var response = await fixture.SendAsync(HttpMethod.Post, RecordsPath(ViewId), ValidValues);

        var record = await ReadJsonAsync(response, HttpStatusCode.Created);
        var id = record.GetProperty("globalRecordId").GetString();
        Assert.NotNull(id);
        Assert.Equal(1, record.GetProperty("recStatus").GetInt32());
        Assert.Equal(WrittenName, record.GetProperty("values").GetProperty(FakeForms.Name).GetString());
        Assert.Equal(RecordPath(ViewId, id), response.Headers.Location?.OriginalString);

        var after = fixture.Store.Records(ViewId);
        Assert.Equal(countBefore + 1, after.Count);
        Assert.Equal(1, after.Single(r => r.GlobalRecordId == id).RecStatus);
        var write = Assert.Single(fixture.Store.WriteCalls);
        Assert.Equal(nameof(IDataStore.CreateRecordAsync), write.Method);
        Assert.Equal(ViewId, Assert.Single(fixture.Permissions.Calls));
    }

    // ---------------------------------------------------------------- the form definition reports both permissions

    public static TheoryData<bool, bool> PermissionPairs() => new()
    {
        { true, true },
        { true, false },
        { false, true },
        { false, false },
    };

    [Theory]
    [MemberData(nameof(PermissionPairs))]
    public async Task The_form_definition_carries_the_login_permissions(bool canInsert, bool canUpdate)
    {
        await using var fixture = await PermissionHost.StartAsync(canInsert, canUpdate);

        using var response = await fixture.SendAsync(HttpMethod.Get, $"/api/forms/{ViewId}");

        var definition = await ReadJsonAsync(response, HttpStatusCode.OK);
        Assert.Equal(JsonValueKind.Object, definition.ValueKind);
        string[] expectedMembers = ["viewId", "name", "pages", "gridColumns", "unsupportedCheckCode", "canInsert", "canUpdate"];
        Assert.Equal(expectedMembers, definition.EnumerateObject().Select(member => member.Name).ToArray());

        Assert.Equal(ViewId, definition.GetProperty("viewId").GetInt32());
        Assert.Equal(FakeForms.RecordsFormName, definition.GetProperty("name").GetString());
        AssertBoolean(canInsert, definition.GetProperty("canInsert"));
        AssertBoolean(canUpdate, definition.GetProperty("canUpdate"));

        Assert.Equal(ViewId, Assert.Single(fixture.Permissions.Calls));
        Assert.Empty(fixture.Store.WriteCalls);
    }

    /// <summary>
    /// Checks request isolation and shared metadata wiring without starting the API or connecting to SQL Server.
    /// </summary>
    [Fact]
    public async Task StoreAndPermissionReaderShareOnlyTheirRequestScope()
    {
        await using var app = ApiHost.Build(new ApiHostOptions { Environment = Environments.Development });
        using var firstRequest = app.Services.CreateScope();
        using var secondRequest = app.Services.CreateScope();
        var first = firstRequest.ServiceProvider;
        var second = secondRequest.ServiceProvider;

        var firstScope = first.GetRequiredService<FormLoadScope>();
        var secondScope = second.GetRequiredService<FormLoadScope>();
        Assert.NotSame(firstScope, secondScope);

        var firstStore = Assert.IsType<SqlServerDataStore>(first.GetRequiredService<IDataStore>());
        var secondStore = Assert.IsType<SqlServerDataStore>(second.GetRequiredService<IDataStore>());
        Assert.NotSame(firstStore, secondStore);
        Assert.Same(firstStore, first.GetRequiredService<IDataStore>());
        Assert.Same(firstScope, firstStore.LoadScope);
        Assert.Same(secondScope, secondStore.LoadScope);

        var firstPermissions = Assert.IsType<PermissionReader>(first.GetRequiredService<IFormPermissions>());
        var secondPermissions = Assert.IsType<PermissionReader>(second.GetRequiredService<IFormPermissions>());
        Assert.NotSame(firstPermissions, secondPermissions);
        Assert.Same(firstPermissions, first.GetRequiredService<IFormPermissions>());
        Assert.Same(firstScope, firstPermissions.LoadScope);
        Assert.Same(secondScope, secondPermissions.LoadScope);

        Type[] consumers = [typeof(FormService), typeof(RecordService), typeof(SearchService), typeof(FieldEventService)];
        foreach (var consumer in consumers)
        {
            var service = first.GetRequiredService(consumer);
            Assert.Same(service, first.GetRequiredService(consumer));
            Assert.NotSame(service, second.GetRequiredService(consumer));
        }

        var interpreter = app.Services.GetRequiredService<CheckCodeInterpreter>();
        Assert.Same(interpreter, first.GetRequiredService<ICheckCodeInterpreter>());
        Assert.Same(interpreter, second.GetRequiredService<ICheckCodeInterpreter>());
        Assert.Same(app.Services.GetRequiredService<DataStoreOptions>(), first.GetRequiredService<DataStoreOptions>());
    }

    [Fact]
    public async Task An_unknown_form_definition_does_not_read_permissions()
    {
        await using var fixture = await PermissionHost.StartAsync(canInsert: false, canUpdate: false);

        using var response = await fixture.SendAsync(HttpMethod.Get, $"/api/forms/{UnknownViewId}");

        await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status404NotFound, ProblemCodes.FormNotFound);
        var call = Assert.Single(fixture.Store.Calls);
        Assert.Equal(nameof(IDataStore.GetFormAsync), call.Method);
        Assert.Equal(UnknownViewId, call.ViewId);
        Assert.Empty(fixture.Permissions.Calls);
    }

    // ---------------------------------------------------------------- shared helpers

    private static string RecordsPath(int viewId) => $"/api/forms/{viewId}/records";

    private static string RecordPath(int viewId, string globalRecordId) =>
        $"{RecordsPath(viewId)}/{Uri.EscapeDataString(globalRecordId)}";

    private static bool IsRecordRead(string method) =>
        method is nameof(IDataStore.GetRecordAsync) or nameof(IDataStore.GetRecordAtAsync);

    // The one assertion of a denied write: the 403 body, no write and no record read reached the store (resolving the
    // form is the only store call allowed), the records are unchanged, and one permission read concerned form 904.
    private static async Task AssertDeniedAsync(PermissionHost fixture, HttpResponseMessage response, string before)
    {
        var problem = await ProblemAssert.AssertProblemAsync(
            response, StatusCodes.Status403Forbidden, ProblemCodes.PermissionDenied);
        Assert.False(problem.TryGetProperty("errors", out _), "A 403 problem carries an errors member.");

        Assert.Empty(fixture.Store.WriteCalls);
        Assert.DoesNotContain(fixture.Store.Calls, call => IsRecordRead(call.Method));
        Assert.All(fixture.Store.Calls, call =>
        {
            Assert.Equal(nameof(IDataStore.GetFormAsync), call.Method);
            Assert.Equal(ViewId, call.ViewId);
        });
        Assert.Equal(before, fixture.Snapshot());
        Assert.Equal(ViewId, Assert.Single(fixture.Permissions.Calls));
    }

    private static void AssertBoolean(bool expected, JsonElement actual) =>
        Assert.Equal(expected ? JsonValueKind.True : JsonValueKind.False, actual.ValueKind);

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(
            response.StatusCode == expected,
            $"Expected status {(int)expected} but got {(int)response.StatusCode}. Body: {body}");
        Assert.Equal(ContractHttp.JsonMediaType, response.Content.Headers.ContentType?.MediaType);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.Clone();
    }

    // One test's store, permissions and host over form 904.
    private sealed class PermissionHost : IAsyncDisposable
    {
        private PermissionHost(FakeDataStore store, FakeFormPermissions permissions, ApiHost host)
        {
            Store = store;
            Permissions = permissions;
            Host = host;
        }

        public FakeDataStore Store { get; }

        public FakeFormPermissions Permissions { get; }

        public ApiHost Host { get; }

        public static async Task<PermissionHost> StartAsync(bool canInsert, bool canUpdate)
        {
            var form = FakeForms.WithRecords();
            var store = new FakeDataStore(form);
            var permissions = new FakeFormPermissions([form.Definition.ViewId])
            {
                CanInsert = canInsert,
                CanUpdate = canUpdate,
            };

            var host = await ApiHost.StartAsync(new ApiHostOptions { DataStore = store, Permissions = permissions });
            return new PermissionHost(store, permissions, host);
        }

        // The id of the first active or the first deleted record of form 904, or of no record at all.
        public string RecordIdOf(string target) => target switch
        {
            "active" => Store.Records(ViewId).First(record => record.RecStatus == 1).GlobalRecordId,
            "deleted" => Store.Records(ViewId).First(record => record.RecStatus == 0).GlobalRecordId,
            "unknown" => Guid.NewGuid().ToString(),
            _ => throw new ArgumentOutOfRangeException(nameof(target), target, "Unknown record target."),
        };

        // RecordDto equality compares its values by reference, so the records are compared as their JSON text.
        public string Snapshot() => JsonSerializer.Serialize(Store.Records(ViewId), ApiJson.Options);

        public Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? body = null) =>
            ContractHttp.SendAsync(Host.Client, method, path, body is null ? null : ContractHttp.Json(body));

        public ValueTask DisposeAsync() => Host.DisposeAsync();
    }
}
