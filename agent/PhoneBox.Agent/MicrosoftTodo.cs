using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;

namespace PhoneBox.Agent;

/// <summary>Microsoft source (read-only by default) for Task board. Only a visible board asks for data.
/// Desktop Settings drives device authorization. Only the protected refresh token survives a restart.</summary>
internal sealed class MicrosoftTodo(string file, IDataProtector protector, HttpClient http, TimeProvider clock) : IDisposable
{
    private const string Authority = "https://login.microsoftonline.com/common/oauth2/v2.0/";
    private const string Lists = "https://graph.microsoft.com/v1.0/me/todo/lists";
    private static string Scope(bool write) => write ? "offline_access Tasks.ReadWrite" : "offline_access Tasks.Read";
    // An owner registration could supply a default here. A user's own app always takes precedence.
    private static readonly Guid? DefaultClientId = null;
    private sealed record Login(Guid Client, string Refresh, bool Write = false);
    private sealed record Pending(Guid Client, Guid Attempt, string Code, DateTimeOffset Until, int Interval, bool Write);
    internal sealed record Card(string Name, string List, DateOnly? Date, bool Star, bool Done, string? Completed)
    {
        internal string? ListId { get; init; }
        internal string? TaskId { get; init; }
        internal Guid? Handle { get; init; }
    }

    internal static void ConfigureProtection(IServiceCollection services) =>
        services.AddDataProtection().SetApplicationName("PhoneBox");

    private Login? SavedLogin()
    {
        try
        {
            if (!File.Exists(file)) return null;
            var login = JsonSerializer.Deserialize<Login>(protector.Unprotect(File.ReadAllBytes(file)));
            return login != null && login.Client != Guid.Empty && !string.IsNullOrEmpty(login.Refresh) ? login : null;
        }
        catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or JsonException
            or IOException or UnauthorizedAccessException) { return null; }
    }

    private readonly SemaphoreSlim gate = new(1);
    // Only desktop sign-in uses gate. Never hold state across a network wait.
    private readonly object state = new();
    private CancellationTokenSource? refresh;
    private readonly SemaphoreSlim renewal = new(1);
    // A task keeps its handle across reads, so a tick on another board still finds it, and gets a new one with each start of
    // the agent. Its due date is part of it: a repeating task that was ticked elsewhere is another task on its next day, and an
    // old row must not tick that one. It is a keyed hash: Graph's own ids stay on this computer. A write in progress belongs to the Graph task.
    private static readonly byte[] HandleKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
    private static Guid HandleOf(string list, string task, string? due) => new(System.Security.Cryptography.HMACSHA256.HashData(
        HandleKey, JsonSerializer.SerializeToUtf8Bytes(new[] { list, task, due })).AsSpan(0, 16));
    private readonly Dictionary<(string List, string Task), CancellationTokenSource> completing = new();
    private Task reading = Task.CompletedTask;
    private Pending? pending;
    private DateTimeOffset nextPoll, renew;
    private string? access;
    private sealed class Cache(bool completed)
    {
        internal bool Completed => completed;
        internal DateTimeOffset NextRead;
        internal Card[]? Cards;
    }
    private Cache open = new(false), finished = new(true);
    private DateTimeOffset Now => clock.GetUtcNow();

    public void Dispose()
    {
        lock (state) Clear();
        http.Dispose();
    }

    private void Clear()
    {
        foreach (var operation in completing.Values) _ = operation.CancelAsync();
        completing.Clear();
        if (refresh != null) _ = refresh.CancelAsync();
        refresh = null;
        reading = Task.CompletedTask;
        pending = null;
        access = null;
        open = new(false);
        finished = new(true);
    }

    private void Save(Login login)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temp = file + "." + Guid.NewGuid();
        try
        {
            var bytes = protector.Protect(JsonSerializer.SerializeToUtf8Bytes(login));
            using (var stream = AppPaths.CreateNewPrivate(temp)) stream.Write(bytes);
            File.Move(temp, file, true);
        }
        finally { File.Delete(temp); }
    }

    private async Task<JsonNode> Identity(string endpoint, Dictionary<string, string> fields, CancellationToken ct)
    {
        using var body = new FormUrlEncodedContent(fields);
        using var response = await http.PostAsync(Authority + endpoint, body, ct);
        // A pending sign-in and an expired grant are both returned as HTTP 400.
        if (response.StatusCode != HttpStatusCode.BadRequest) response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonNode>(ct) ?? throw new InvalidDataException();
    }

    private void Accept(Guid client, JsonNode token, bool write, string? previous = null)
    {
        var refresh = (string?)token["refresh_token"] ?? previous;
        var bearer = (string?)token["access_token"];
        if (string.IsNullOrEmpty(refresh) || string.IsNullOrEmpty(bearer)) throw new InvalidDataException();
        if (write && ((string?)token["scope"])?.Split(' ').Contains("Tasks.ReadWrite", StringComparer.OrdinalIgnoreCase) != true)
            throw new InvalidDataException();
        if (refresh != previous || OperatingSystem.IsWindows()) Save(new Login(client, refresh, write));
        // Refreshing the existing account must not cancel another sign-in awaiting confirmation.
        access = bearer;
        renew = Now.AddSeconds(((int?)token["expires_in"] ?? 60) - 60);
    }

    // Settings receives the short user code once. The device code and both tokens stay private.
    internal async Task<IResult> Account(string action, Guid? client, Guid? attempt, CancellationToken ct, bool write = false)
    {
        if (action == "status")
        {
            lock (state)
            {
                var login = SavedLogin();
                return Results.Json(new { connected = login != null, write = login?.Write == true });
            }
        }
        await gate.WaitAsync(ct);
        try
        {
            if (action == "disconnect")
            {
                lock (state)
                {
                    Clear();
                    File.Delete(file);
                }
                return Results.Json(new { connected = false });
            }
            if (action == "connect" && (client ?? DefaultClientId) is Guid id && id != Guid.Empty)
            {
                var result = await Identity("devicecode", new() { ["client_id"] = id.ToString(), ["scope"] = Scope(write) }, ct);
                var userCode = (string?)result["user_code"];
                var code = (string?)result["device_code"];
                if (string.IsNullOrEmpty(code) || string.IsNullOrEmpty(userCode)) return Results.BadRequest();
                pending = new(id, Guid.NewGuid(), code, Now.AddSeconds((int)result["expires_in"]!),
                    Math.Max(5, (int?)result["interval"] ?? 5), write);
                nextPoll = Now.AddSeconds(pending.Interval);
                return Results.Json(new { userCode, attempt = pending.Attempt, interval = pending.Interval });
            }
            if (action != "poll" || pending is not { } p || p.Attempt != attempt) return Results.BadRequest();
            if (p.Until <= Now) { pending = null; return Results.BadRequest(); }
            if (Now < nextPoll) return Results.Json(new { interval = p.Interval });
            nextPoll = Now.AddSeconds(p.Interval);
            var token = await Identity("token", new()
            {
                ["client_id"] = p.Client.ToString(), ["device_code"] = p.Code,
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code"
            }, ct);
            var error = (string?)token["error"];
            if (error == "slow_down")
            {
                pending = p with { Interval = p.Interval + 5 };
                nextPoll = Now.AddSeconds(pending.Interval);
                return Results.Json(new { interval = pending.Interval });
            }
            if (error == "authorization_pending") return Results.Json(new { interval = p.Interval });
            pending = null;
            if (error != null) return Results.BadRequest();
            lock (state)
            {
                Clear();
                Accept(p.Client, token, p.Write);
            }
            return Results.Json(new { connected = true, write = p.Write });
        }
        catch (Exception) { return Results.StatusCode(502); } // Never relay identity errors or credentials.
        finally { gate.Release(); }
    }

    // Older agents ignore source. Remove the Trello permission even on disabled stack cards.
    internal static void RemoveTrelloOpen(WidgetConfig widget)
    {
        if (widget.Type == "trello" && widget.Str("source") == "todo") widget.Options?.Remove("open");
        if (widget.Type != "stack" || widget.Options == null || !widget.Options.TryGetValue("widgets", out var raw)) return;
        var encoded = raw.ValueKind == JsonValueKind.String;
        try
        {
            if (JsonNode.Parse(encoded ? raw.GetString()! : raw.GetRawText()) is not JsonArray items) return;
            var changed = false;
            foreach (var item in items.OfType<JsonObject>())
                if (item["type"]?.ToString() == "trello" && item["options"] is JsonObject options &&
                    options["source"]?.ToString() == "todo")
                    changed |= options.Remove("open");
            if (changed) widget.Set("widgets", encoded ? items.ToJsonString() : (object)items);
        }
        catch (JsonException) { } // Same malformed cards ignored by StackWidgets.Children.
    }

    internal static string? View(AgentConfig config, string? key)
    {
        // Pairing authenticates a shared key, not the device name. Never use PagesFor's fallback here.
        // A sub page belongs to every phone: it opens from a key on any page and has no place in a phone's selection.
        var pages = config.Pages.Where(page => page.SubPage == true || config.Phones.All(phone =>
            phone.Pages is not { Count: > 0 } || phone.Pages.Contains(page.Id)));
        var board = PanelWidgets.FindOnPages(pages, key, TrelloMonitor.WidgetType);
        return board?.Str("source") == "todo" ? board.Str("view") ?? "all" : null;
    }

    internal async Task<IResult> Panel(Func<string?> view, CancellationToken ct, bool force = false)
    {
        // Serialize token renewal, but fetch completed history only for a requesting Completed board.
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (view() is not { } selected) return Results.NotFound();
            Task work;
            lock (state)
            {
                if (SavedLogin() is not { } login) return Results.Json(new { enabled = false });
                var cache = selected == "completed" ? finished : open;
                // Consume a manual request once, including when we join an in-flight read.
                // A failed read has no cards: leave its retry deadline in place.
                if (force && cache.Cards != null) cache.NextRead = default;
                force = false;
                var remaining = cache.NextRead - Now;
                if (remaining > TimeSpan.Zero)
                {
                    if (cache.Cards == null) return Results.StatusCode(503);
                    var today = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
                    var shown = Filter(cache.Cards, selected, today).Take(200)
                        .Select(c => new { name = c.Name, list = c.List, date = c.Date, star = c.Star, done = c.Done, task = login.Write ? c.Handle : null });
                    return Results.Json(new { enabled = true, refreshInMs = (int)Math.Ceiling(remaining.TotalMilliseconds), snapshot = new { connected = true, cards = shown } });
                }
                if (refresh == null)
                {
                    refresh = new(TimeSpan.FromMinutes(2), clock);
                    reading = Refresh(view, refresh, cache);
                }
                work = reading;
            }
            // A panel timeout ends just this wait. Recheck authorization and cache after any shared read.
            await work.WaitAsync(ct);
        }
    }

    // Reads and ticks share a token. Only one caller rotates the saved grant at a time.
    private async Task<(string Token, bool Write)?> Bearer(bool write, CancellationToken ct)
    {
        await renewal.WaitAsync(ct);
        try
        {
            Login login;
            lock (state)
            {
                ct.ThrowIfCancellationRequested();
                if (SavedLogin() is not { } current || (write && !current.Write)) return null;
                if (access != null && Now < renew) return (access, current.Write);
                login = current;
            }
            var token = await Identity("token", new()
            {
                ["client_id"] = login.Client.ToString(), ["grant_type"] = "refresh_token",
                ["refresh_token"] = login.Refresh, ["scope"] = Scope(login.Write)
            }, ct);
            lock (state)
            {
                // Disconnect and account replacement cancel all registered reads and writes.
                ct.ThrowIfCancellationRequested();
                if ((string?)token["error"] == "invalid_grant")
                {
                    File.Delete(file);
                    access = null;
                    return null;
                }
                Accept(login.Client, token, login.Write, login.Refresh);
                return (access!, login.Write);
            }
        }
        finally { renewal.Release(); }
    }

    // Only the opaque handle leaves the computer. Resolve it against this board's current 200 rows.
    internal async Task<IResult> Complete(Func<string?> view, Guid task, CancellationToken ct)
    {
        if (view() is not { } selected || selected == "completed") return Results.NotFound();
        var sent = false;
        var accepted = false;
        Card card;
        (string List, string Task) key;
        CancellationTokenSource operation;
        lock (state)
        {
            if (SavedLogin()?.Write != true) return Results.NotFound();
            if (open.Cards == null || Now >= open.NextRead) return Results.Conflict();
            var today = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
            var found = Filter(open.Cards, selected, today).Take(200).FirstOrDefault(c => c.Handle == task);
            if (found == null) return Results.NotFound();
            key = (found.ListId!, found.TaskId!);
            if (completing.ContainsKey(key)) return Results.Conflict();
            card = found;
            completing[key] = operation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        }
        try
        {
            if (await Bearer(true, operation.Token) is not { } bearer || view() != selected) return Results.NotFound();
            lock (state)
            {
                operation.Token.ThrowIfCancellationRequested();
                if (open.Cards == null || !open.Cards.Contains(card) || Now >= open.NextRead) return Results.Conflict();
            }
            var url = Lists + "/" + Uri.EscapeDataString(key.List) + "/tasks/" + Uri.EscapeDataString(key.Task);
            using var request = new HttpRequestMessage(HttpMethod.Patch, url)
            {
                Content = JsonContent.Create(new { status = "completed" })
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer.Token);
            sent = true;
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, operation.Token);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                lock (state) { if (access == bearer.Token) access = null; }
            }
            response.EnsureSuccessStatusCode();
            accepted = true;
            return Results.Json(new { ok = true });
        }
        catch (Exception) { return Results.StatusCode(502); }
        finally
        {
            lock (state)
            {
                if (completing.TryGetValue(key, out var current) && current == operation)
                {
                    completing.Remove(key);
                    // Keep other checkboxes usable. A lost answer or a concurrent refresh needs a fresh read.
                    if (accepted && open.Cards != null && open.Cards.Contains(card) && Now < open.NextRead)
                        open.Cards = open.Cards.Where(c => (c.ListId, c.TaskId) != key).ToArray();
                    else if (sent) open = new(false);
                    if (sent) finished = new(true);
                }
                operation.Dispose();
            }
        }
    }

    private async Task Refresh(Func<string?> view, CancellationTokenSource job, Cache cache)
    {
        await Task.Yield();
        var ct = job.Token;
        bool Active() => view() is { } current && (current == "completed") == cache.Completed;
        try
        {
            if (!Active()) return;
            if (await Bearer(false, ct) is not { } bearer) return;
            var result = await Read(http, bearer.Token, ct, Active, cache.Completed, bearer.Write);
            if (!Active()) return;
            lock (state)
            {
                if (refresh != job) return;
                ct.ThrowIfCancellationRequested();
                cache.Cards = result;
                cache.NextRead = Now.AddMinutes(1);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !Active()) { }
        catch (Exception error)
        {
            lock (state)
            {
                if (refresh == job)
                {
                    if (error is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized }) access = null;
                    cache.Cards = null;
                    cache.NextRead = Now.AddMinutes(1);
                }
            }
        }
        finally
        {
            lock (state)
            {
                if (refresh == job) refresh = null;
                job.Dispose();
            }
        }
    }

    internal static IEnumerable<Card> Filter(Card[] tasks, string view, DateOnly today)
    {
        if (view == "completed") return tasks.Where(t => t.Done).OrderByDescending(t => t.Completed, StringComparer.Ordinal);
        return tasks.Where(t => !t.Done && (view switch
        {
            "today" => t.Date == today,
            "important" => t.Star,
            "planned" => t.Date != null,
            _ => true
        })).OrderBy(t => t.Date ?? DateOnly.MaxValue).ThenByDescending(t => t.Star);
    }

    internal static async Task<Card[]> Read(HttpClient client, string token, CancellationToken ct, Func<bool>? active = null, bool completed = false, bool write = false)
    {
        async Task<List<T>> Pages<T>(string path, Func<JsonNode, T> project, string query = "", int limit = int.MaxValue)
        {
            // Some personal accounts reject $select. Retain only the fields needed for the board.
            string? next = path + "?$top=100" + query;
            var endpoint = new Uri(path);
            var items = new List<T>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            // 100 pages are 10,000 rows: a longer list is read that far rather than failing the whole board
            while (next != null && items.Count < limit && seen.Count < 100)
            {
                if (!Uri.TryCreate(next, UriKind.Absolute, out var uri) ||
                    uri.GetLeftPart(UriPartial.Authority) != "https://graph.microsoft.com" ||
                    Uri.UnescapeDataString(uri.AbsolutePath) != Uri.UnescapeDataString(endpoint.AbsolutePath) ||
                    !seen.Add(next))
                    throw new InvalidDataException();
                if (active?.Invoke() == false) throw new OperationCanceledException();
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var response = await client.SendAsync(request, ct);
                response.EnsureSuccessStatusCode();
                var page = await response.Content.ReadFromJsonAsync<JsonNode>(ct);
                foreach (var row in page!["value"]!.AsArray()) items.Add(project(row!));
                next = (string?)page["@odata.nextLink"];
            }
            return items;
        }

        var lists = await Pages(Lists, r => (Id: (string)r["id"]!, Name: (string)r["displayName"]!));
        using var slots = new SemaphoreSlim(4);
        var groups = await Task.WhenAll(lists.Select(async source =>
        {
            if (string.IsNullOrEmpty(source.Id) || source.Id is "." or "..") throw new InvalidDataException();
            await slots.WaitAsync(ct);
            try
            {
                var path = Lists + "/" + Uri.EscapeDataString(source.Id) + "/tasks";
                Card Project(JsonNode r)
                {
                    var due = ((string?)r["dueDateTime"]?["dateTime"])?.Split('T')[0];
                    var taskId = (string?)r["id"];
                    var editable = write && !completed && !string.IsNullOrEmpty(taskId) && taskId is not ("." or "..");
                    return new Card((string?)r["title"] ?? "", source.Name,
                        DateOnly.TryParseExact(due, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null,
                        (string?)r["importance"] == "high", (string?)r["status"] == "completed",
                        (string?)r["completedDateTime"]?["dateTime"])
                    {
                        ListId = editable ? source.Id : null, TaskId = editable ? taskId : null,
                        Handle = editable ? HandleOf(source.Id, taskId!, due) : null
                    };
                }

                // No list can contribute more than 200 entries to the global newest 200.
                var query = completed
                    ? "&$filter=status eq 'completed'&$orderby=completedDateTime/dateTime desc"
                    : "&$filter=status ne 'completed'";
                List<Card> rows;
                try { rows = await Pages(path, Project, query, completed ? 200 : int.MaxValue); }
                catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotImplemented)
                {
                    // Some accounts reject OData filters or sorting. Read all pages and filter locally.
                    rows = await Pages(path, Project);
                }
                return rows.Where(card => card.Done == completed);
            }
            finally { slots.Release(); }
        }));
        var all = groups.SelectMany(g => g);
        return completed ? all.OrderByDescending(c => c.Completed, StringComparer.Ordinal).Take(200).ToArray() : all.ToArray();
    }
}
