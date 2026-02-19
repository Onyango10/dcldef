using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using MySqlConnector;

try
{
    var connStr = "Server=localhost;Database=Mylocalserver;User=root;Password=Onyango@79;";
    var checklistId = "e0a8245f-cf37-41e9-bb33-f44eb0fce52b";

    await using var conn = new MySqlConnection(connStr);
    await conn.OpenAsync();

    async Task QueryAndPrint(string sql, string label)
    {
        await using var cmd = new MySqlCommand(sql, conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        var rows = new List<Dictionary<string, object?>>();
        while (await reader.ReadAsync())
        {
            var row = new Dictionary<string, object?>();
            for (int i = 0; i < reader.FieldCount; i++)
            {
                var name = reader.GetName(i);
                var val = await reader.IsDBNullAsync(i) ? null : reader.GetValue(i);
                row[name] = val;
            }
            rows.Add(row);
        }
        await reader.CloseAsync();
        Console.WriteLine($"--- {label} ({rows.Count} rows) ---");
        Console.WriteLine(JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true }));
    }

    var q1 = $"SELECT Id, ChecklistId, FileName, FileUrl, FileSize, FileType, UploadedBy, CreatedAt FROM Uploads WHERE ChecklistId = '{checklistId}';";
    var q2 = $"SELECT Id, ChecklistId, FileName, FileUrl, UploadedById, UploadedByRole, UploadedAt FROM SupportingDocs WHERE ChecklistId = '{checklistId}';";

    await QueryAndPrint(q1, "Uploads");
    await QueryAndPrint(q2, "SupportingDocs");
    
    var q3 = $"SELECT Id, Name, Email, Role FROM Users WHERE Id = '2a7007c2-53c6-4e4f-8d97-c9e67cb7ea46';";
    var q4 = $"SELECT Id, DclNo, CreatedById, Status, CreatedAt FROM Checklists WHERE Id = '{checklistId}';";
    await QueryAndPrint(q3, "UploaderUser (by UploadedById)");
    await QueryAndPrint(q4, "Checklist");

    // Update SupportingDocs.UploadedByRole to match Users.Role for the uploader
    var updateSql = $"UPDATE SupportingDocs sd JOIN Users u ON sd.UploadedById = u.Id SET sd.UploadedByRole = u.Role WHERE sd.ChecklistId = '{checklistId}' AND sd.UploadedById IS NOT NULL;";
    await using (var updCmd = new MySqlCommand(updateSql, conn))
    {
        var affected = await updCmd.ExecuteNonQueryAsync();
        Console.WriteLine($"--- UPDATE affected rows: {affected} ---");
    }

    // Re-query SupportingDocs to show updated role
    await QueryAndPrint(q2, "SupportingDocs (after update)");

    // --- GLOBAL CHECK: find SupportingDocs rows where UploadedByRole disagrees with Users.Role ---
    var qMismatch = @"SELECT sd.Id, sd.ChecklistId, sd.FileName, sd.UploadedById, sd.UploadedByRole AS SupportingDocsRole, u.Role AS UsersRole
FROM SupportingDocs sd
LEFT JOIN Users u ON sd.UploadedById = u.Id
WHERE sd.UploadedById IS NOT NULL
AND (sd.UploadedByRole IS NULL OR sd.UploadedByRole <> u.Role);";

    await QueryAndPrint(qMismatch, "SupportingDocs role mismatches (before global update)");

    var updateGlobal = @"UPDATE SupportingDocs sd
JOIN Users u ON sd.UploadedById = u.Id
SET sd.UploadedByRole = u.Role
WHERE sd.UploadedById IS NOT NULL
AND (sd.UploadedByRole IS NULL OR sd.UploadedByRole <> u.Role);";

    await using (var updCmd2 = new MySqlCommand(updateGlobal, conn))
    {
        var affected2 = await updCmd2.ExecuteNonQueryAsync();
        Console.WriteLine($"--- GLOBAL UPDATE affected rows: {affected2} ---");
    }

    await QueryAndPrint(qMismatch, "SupportingDocs role mismatches (after global update)");

    // --- Export full SupportingDocs audit to CSV ---
    var csvPath = Path.Combine(Directory.GetCurrentDirectory(), "audit_supportingdocs.csv");
    var qAll = @"SELECT sd.Id, sd.ChecklistId, sd.FileName, sd.FileUrl, sd.UploadedById, sd.UploadedByRole, u.Role AS UsersRole, sd.UploadedAt
FROM SupportingDocs sd
LEFT JOIN Users u ON sd.UploadedById = u.Id;";

    await using (var cmdAll = new MySqlCommand(qAll, conn))
    await using (var readerAll = await cmdAll.ExecuteReaderAsync())
    {
        using var sw = new StreamWriter(csvPath, false);
        sw.WriteLine("Id,ChecklistId,FileName,FileUrl,UploadedById,UploadedByRole,UsersRole,UploadedAt");
        while (await readerAll.ReadAsync())
        {
            string GetSafe(int i) => readerAll.IsDBNull(i) ? "" : readerAll.GetValue(i)?.ToString() ?? "";
            string Escape(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";

            var id = GetSafe(0);
            var checklistIdVal = GetSafe(1);
            var fileName = GetSafe(2);
            var fileUrl = GetSafe(3);
            var uploadedById = GetSafe(4);
            var uploadedByRole = GetSafe(5);
            var usersRole = GetSafe(6);
            var uploadedAt = GetSafe(7);

            sw.WriteLine(string.Join(",", new[] { Escape(id), Escape(checklistIdVal), Escape(fileName), Escape(fileUrl), Escape(uploadedById), Escape(uploadedByRole), Escape(usersRole), Escape(uploadedAt) }));
        }
        sw.Flush();
    }

    Console.WriteLine($"--- CSV export written: {csvPath} ---");
}
catch (Exception ex)
{
    Console.Error.WriteLine("ERROR: " + ex.Message);
    Console.Error.WriteLine(ex.StackTrace);
    Environment.Exit(1);
}