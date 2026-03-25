using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.SqlClient;

// Tracks pending forcesave completions: fileId → TaskCompletionSource
var pendingSaves = new ConcurrentDictionary<int, TaskCompletionSource<bool>>();

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddCors(options =>
    options.AddDefaultPolicy(p => p.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader()));

builder.Services.AddHttpClient();
builder.WebHost.UseUrls("http://0.0.0.0:80");

var app = builder.Build();
app.UseCors();

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? throw new Exception("Connection string 'DefaultConnection' is missing.");

// ── DB init with retry ────────────────────────────────────────────────────────
var masterConnectionString = connectionString
    .Replace("Database=OnlyOfficeDB", "Database=master")
    .Replace("Initial Catalog=OnlyOfficeDB", "Initial Catalog=master");

Console.WriteLine("Waiting for SQL Server...");
for (int attempt = 1; attempt <= 30; attempt++)
{
    try
    {
        // Connect to master first to create the database if it doesn't exist
        await using var masterConn = new SqlConnection(masterConnectionString);
        await masterConn.OpenAsync();
        await using var createDbCmd = masterConn.CreateCommand();
        createDbCmd.CommandText = """
            IF NOT EXISTS (SELECT 1 FROM sys.databases WHERE name = 'OnlyOfficeDB')
            CREATE DATABASE OnlyOfficeDB
            """;
        await createDbCmd.ExecuteNonQueryAsync();

        // Now connect to OnlyOfficeDB and create the table
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            IF NOT EXISTS (SELECT 1 FROM sysobjects WHERE name='Documents' AND xtype='U')
            CREATE TABLE Documents (
                Id          INT            IDENTITY(1,1) PRIMARY KEY,
                FileName    NVARCHAR(255)  NOT NULL,
                Content     VARBINARY(MAX) NOT NULL,
                ContentType NVARCHAR(100)  NOT NULL DEFAULT 'application/vnd.openxmlformats-officedocument.wordprocessingml.document',
                UploadedAt  DATETIME2      NOT NULL DEFAULT GETUTCDATE(),
                UpdatedAt   DATETIME2      NOT NULL DEFAULT GETUTCDATE()
            )
            """;
        await cmd.ExecuteNonQueryAsync();
        Console.WriteLine("Database ready.");
        break;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"  Attempt {attempt}/30 failed: {ex.Message}");
        if (attempt == 30) throw;
        await Task.Delay(2000);
    }
}

// ── GET /api/files ────────────────────────────────────────────────────────────
app.MapGet("/api/files", async () =>
{
    await using var conn = new SqlConnection(connectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT Id, FileName, UploadedAt, UpdatedAt FROM Documents ORDER BY UploadedAt DESC";
    await using var reader = await cmd.ExecuteReaderAsync();
    var files = new List<object>();
    while (await reader.ReadAsync())
        files.Add(new
        {
            id         = reader.GetInt32(0),
            fileName   = reader.GetString(1),
            uploadedAt = reader.GetDateTime(2),
            updatedAt  = reader.GetDateTime(3)
        });
    return Results.Ok(files);
});

// ── POST /api/files/upload ────────────────────────────────────────────────────
app.MapPost("/api/files/upload", async (HttpRequest request) =>
{
    if (!request.HasFormContentType)
        return Results.BadRequest("Expected multipart/form-data.");

    var form = await request.ReadFormAsync();
    var file = form.Files.GetFile("file");
    if (file is null)
        return Results.BadRequest("No file provided.");

    if (!file.FileName.EndsWith(".docx", StringComparison.OrdinalIgnoreCase))
        return Results.BadRequest("Only .docx files are supported.");

    await using var ms = new MemoryStream();
    await file.CopyToAsync(ms);
    var bytes = ms.ToArray();

    await using var conn = new SqlConnection(connectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
        INSERT INTO Documents (FileName, Content, ContentType)
        OUTPUT INSERTED.Id, INSERTED.FileName, INSERTED.UploadedAt
        VALUES (@FileName, @Content, @ContentType)
        """;
    cmd.Parameters.AddWithValue("@FileName",    file.FileName);
    cmd.Parameters.AddWithValue("@Content",     bytes);
    cmd.Parameters.AddWithValue("@ContentType", file.ContentType);

    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return Results.Ok(new
    {
        id         = reader.GetInt32(0),
        fileName   = reader.GetString(1),
        uploadedAt = reader.GetDateTime(2)
    });
});

// ── GET /api/files/{id}/download ─────────────────────────────────────────────
app.MapGet("/api/files/{id:int}/download", async (int id) =>
{
    await using var conn = new SqlConnection(connectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT FileName, Content, ContentType FROM Documents WHERE Id = @Id";
    cmd.Parameters.AddWithValue("@Id", id);
    await using var reader = await cmd.ExecuteReaderAsync();
    if (!await reader.ReadAsync()) return Results.NotFound();

    var fileName    = reader.GetString(0);
    var content     = (byte[])reader["Content"];
    var contentType = reader.GetString(2);
    return Results.File(content, contentType, fileName);
});

// ── DELETE /api/files/{id} ───────────────────────────────────────────────────
app.MapDelete("/api/files/{id:int}", async (int id) =>
{
    await using var conn = new SqlConnection(connectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "DELETE FROM Documents WHERE Id = @Id";
    cmd.Parameters.AddWithValue("@Id", id);
    var rows = await cmd.ExecuteNonQueryAsync();
    return rows > 0 ? Results.Ok() : Results.NotFound();
});

// ── GET /api/editor-config/{id} ──────────────────────────────────────────────
app.MapGet("/api/editor-config/{id:int}", async (int id) =>
{
    await using var conn = new SqlConnection(connectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT FileName, UpdatedAt FROM Documents WHERE Id = @Id";
    cmd.Parameters.AddWithValue("@Id", id);
    await using var reader = await cmd.ExecuteReaderAsync();
    if (!await reader.ReadAsync()) return Results.NotFound();

    var fileName  = reader.GetString(0);
    var updatedAt = reader.GetDateTime(1);

    // Key changes when file is updated
    var keySource = $"{id}:{fileName}:{updatedAt:O}";
    var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(keySource)))[..16].ToLower();

    return Results.Json(new
    {
        document = new
        {
            fileType    = "docx",
            key         = key,
            title       = fileName,
            url         = $"http://backend/api/files/{id}/download",
            permissions = new
            {
                edit      = true,
                fillForms = true,
                download  = true,
                print     = true,
                copy      = true
            }
        },
        documentType = "word",
        editorConfig = new
        {
            callbackUrl   = $"http://backend/api/callback?fileId={id}",
            mode          = "edit",
            user          = new { id = "user-1", name = "Test User" },
            customization = new
            {
                close         = new { visible = false },
                forcesave     = true,
                compactHeader = true,
                toolbar       = false,
                statusBar     = false,
                hideNotes     = true,
                hideRightMenu = true
            }
        }
    });
});

// ── POST /api/callback ────────────────────────────────────────────────────────
app.MapPost("/api/callback", async (int fileId, HttpRequest request, IHttpClientFactory httpClientFactory) =>
{
    CallbackBody? body = null;
    try
    {
        body = await JsonSerializer.DeserializeAsync<CallbackBody>(
            request.Body,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
    }
    catch (Exception ex) { Console.Error.WriteLine($"Callback parse error: {ex.Message}"); }

    // Status 2 = session ended (save), Status 6 = forcesave
    if ((body?.Status == 2 || body?.Status == 6) && !string.IsNullOrWhiteSpace(body.Url))
    {
        try
        {
            // OnlyOffice sends localhost in the URL, but inside Docker we must
            // reach it via its service name instead.
            var downloadUrl = body.Url
                .Replace("http://localhost/",  "http://onlyoffice/")
                .Replace("https://localhost/", "http://onlyoffice/");

            var client  = httpClientFactory.CreateClient();
            var content = await client.GetByteArrayAsync(downloadUrl);

            await using var conn = new SqlConnection(connectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE Documents SET Content = @Content, UpdatedAt = GETUTCDATE() WHERE Id = @Id";
            cmd.Parameters.AddWithValue("@Content", content);
            cmd.Parameters.AddWithValue("@Id",      fileId);
            await cmd.ExecuteNonQueryAsync();
            Console.WriteLine($"Saved document id={fileId} (status={body.Status})");
        }
        catch (Exception ex) { Console.Error.WriteLine($"Callback save error: {ex.Message}"); }
        finally
        {
            // Signal any waiting forcesave request
            if (pendingSaves.TryRemove(fileId, out var tcs))
                tcs.TrySetResult(true);
        }
    }

    return Results.Json(new { error = 0 });
});

// ── POST /api/files/{id}/forcesave ───────────────────────────────────────────
// Triggers an immediate OnlyOffice forcesave and waits (up to 10s) for the
// callback to confirm the document has been written to the DB.
app.MapPost("/api/files/{id:int}/forcesave", async (int id, IHttpClientFactory httpClientFactory) =>
{
    // Build the document key the same way as editor-config
    await using var conn = new SqlConnection(connectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT FileName, UpdatedAt FROM Documents WHERE Id = @Id";
    cmd.Parameters.AddWithValue("@Id", id);
    await using var reader = await cmd.ExecuteReaderAsync();
    if (!await reader.ReadAsync()) return Results.NotFound();

    var fileName  = reader.GetString(0);
    var updatedAt = reader.GetDateTime(1);
    var keySource = $"{id}:{fileName}:{updatedAt:O}";
    var key       = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(keySource)))[..16].ToLower();
    await reader.CloseAsync();

    // Register a completion source before calling OO so we don't miss the callback
    var tcs = pendingSaves.GetOrAdd(id, _ => new TaskCompletionSource<bool>());

    try
    {
        var client   = httpClientFactory.CreateClient();
        var response = await client.PostAsJsonAsync(
            "http://onlyoffice/coauthoring/CommandService.ashx",
            new { c = "forcesave", key });
        Console.WriteLine($"Forcesave command for id={id}: {await response.Content.ReadAsStringAsync()}");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Forcesave command error: {ex.Message}");
        pendingSaves.TryRemove(id, out _);
        return Results.Ok(new { saved = false });
    }

    // Wait up to 10 seconds for the callback to confirm the save
    var completed = await Task.WhenAny(tcs.Task, Task.Delay(10_000)) == tcs.Task;
    pendingSaves.TryRemove(id, out _);
    return Results.Ok(new { saved = completed });
});

// ── POST /api/aspose/save/{id} ───────────────────────────────────────────────
app.MapPost("/api/aspose/save/{id:int}", async (int id, HttpRequest request) =>
{
    using var reader = new StreamReader(request.Body, Encoding.UTF8);
    var html = await reader.ReadToEndAsync();

    using var inputStream = new MemoryStream(Encoding.UTF8.GetBytes(html));
    var loadOptions = new Aspose.Words.Loading.LoadOptions
    {
        LoadFormat = Aspose.Words.LoadFormat.Html
    };
    var doc = new Aspose.Words.Document(inputStream, loadOptions);

    using var outputStream = new MemoryStream();
    doc.Save(outputStream, Aspose.Words.SaveFormat.Docx);
    var bytes = outputStream.ToArray();

    await using var conn = new SqlConnection(connectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "UPDATE Documents SET Content = @Content, UpdatedAt = GETUTCDATE() WHERE Id = @Id";
    cmd.Parameters.AddWithValue("@Content", bytes);
    cmd.Parameters.AddWithValue("@Id", id);
    var rows = await cmd.ExecuteNonQueryAsync();
    return rows > 0 ? Results.Ok() : Results.NotFound();
});

// ── GET /api/syncfusion/sfdt/{id} ────────────────────────────────────────────
app.MapGet("/api/syncfusion/sfdt/{id:int}", async (int id) =>
{
    await using var conn = new SqlConnection(connectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT Content FROM Documents WHERE Id = @Id";
    cmd.Parameters.AddWithValue("@Id", id);
    await using var reader = await cmd.ExecuteReaderAsync();
    if (!await reader.ReadAsync()) return Results.NotFound();

    var content = (byte[])reader["Content"];
    using var stream = new MemoryStream(content);
    var doc  = Syncfusion.EJ2.DocumentEditor.WordDocument.Load(stream,
                   Syncfusion.EJ2.DocumentEditor.FormatType.Docx);
    var sfdt = Newtonsoft.Json.JsonConvert.SerializeObject(doc);
    doc.Dispose();
    return Results.Content(sfdt, "application/json");
});

// ── POST /api/syncfusion/save/{id} ───────────────────────────────────────────
app.MapPost("/api/syncfusion/save/{id:int}", async (int id, HttpRequest request) =>
{
    if (!request.HasFormContentType) return Results.BadRequest("Expected multipart/form-data.");
    var form = await request.ReadFormAsync();
    var file = form.Files.GetFile("file");
    if (file is null) return Results.BadRequest("No file provided.");

    await using var ms = new MemoryStream();
    await file.CopyToAsync(ms);
    var bytes = ms.ToArray();

    await using var conn = new SqlConnection(connectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "UPDATE Documents SET Content = @Content, UpdatedAt = GETUTCDATE() WHERE Id = @Id";
    cmd.Parameters.AddWithValue("@Content", bytes);
    cmd.Parameters.AddWithValue("@Id", id);
    var rows = await cmd.ExecuteNonQueryAsync();
    return rows > 0 ? Results.Ok() : Results.NotFound();
});

// ── GET /api/aspose/preview/{id} ─────────────────────────────────────────────
app.MapGet("/api/aspose/preview/{id:int}", async (int id) =>
{
    await using var conn = new SqlConnection(connectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT Content FROM Documents WHERE Id = @Id";
    cmd.Parameters.AddWithValue("@Id", id);
    await using var reader = await cmd.ExecuteReaderAsync();
    if (!await reader.ReadAsync()) return Results.NotFound();

    var content = (byte[])reader["Content"];

    using var inputStream = new MemoryStream(content);
    var doc = new Aspose.Words.Document(inputStream);

    var saveOptions = new Aspose.Words.Saving.HtmlSaveOptions
    {
        ExportImagesAsBase64      = true,
        CssStyleSheetType         = Aspose.Words.Saving.CssStyleSheetType.Embedded,
        ExportDocumentProperties  = false,
        ExportFontResources       = false,
        ExportOriginalUrlForLinkedImages = false
    };

    using var outputStream = new MemoryStream();
    doc.Save(outputStream, saveOptions);
    var html = Encoding.UTF8.GetString(outputStream.ToArray());

    return Results.Content(html, "text/html; charset=utf-8");
});

app.Run();

// Removes w:enforcement from word/settings.xml inside the DOCX zip
static byte[] StripDocumentProtection(byte[] docxBytes)
{
    try
    {
        using var input  = new MemoryStream(docxBytes);
        using var output = new MemoryStream();
        using (var zipIn  = new System.IO.Compression.ZipArchive(input,  System.IO.Compression.ZipArchiveMode.Read))
        using (var zipOut = new System.IO.Compression.ZipArchive(output, System.IO.Compression.ZipArchiveMode.Create))
        {
            foreach (var entry in zipIn.Entries)
            {
                var outEntry = zipOut.CreateEntry(entry.FullName, System.IO.Compression.CompressionLevel.Optimal);
                using var inStream  = entry.Open();
                using var outStream = outEntry.Open();

                if (entry.FullName == "word/settings.xml")
                {
                    using var sr = new System.IO.StreamReader(inStream);
                    var xml = sr.ReadToEnd();
                    // Remove the documentProtection element entirely
                    xml = System.Text.RegularExpressions.Regex.Replace(
                        xml,
                        @"<w:documentProtection[^/]*/?>",
                        string.Empty);
                    var xmlBytes = System.Text.Encoding.UTF8.GetBytes(xml);
                    outStream.Write(xmlBytes, 0, xmlBytes.Length);
                }
                else
                {
                    inStream.CopyTo(outStream);
                }
            }
        }
        return output.ToArray();
    }
    catch
    {
        return docxBytes; // return original if anything fails
    }
}

public class CallbackBody
{
    [JsonPropertyName("status")] public int     Status { get; set; }
    [JsonPropertyName("url")]    public string? Url    { get; set; }
}
