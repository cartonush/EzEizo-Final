using System.Data;
using System.Data.OleDb;
using System.Text.Json;

namespace EzEizo.Desktop;

internal sealed class AccessStore : IDisposable
{
    private static readonly string[] Tables =
    [
        "Users", "Squadrons", "Aircraft", "Locations", "Systems", "Components", "Forms",
        "FaultDetails", "KeyLoadDetails", "FormParticipants", "KeyLoadAircraft", "FormActions",
        "FormUnits", "FormTools", "FormMaterials", "FormInspections", "FormSignatures",
        "FormNotes", "AircraftConstants", "FormEvents", "ToolCatalog", "Attendance",
        "DutyAssignments", "EditLocks", "Metadata"
    ];

    private readonly string databasePath;

    public AccessStore(string databasePath) => this.databasePath = databasePath;

    private OleDbConnection Connect()
    {
        var connection = new OleDbConnection($"Provider=Microsoft.ACE.OLEDB.16.0;Data Source={databasePath};Persist Security Info=False;");
        connection.Open();
        return connection;
    }

    public void VerifyAndInitialize()
    {
        if (!File.Exists(databasePath))
            throw new FileNotFoundException("קובץ הנתונים data/EzEizo.accdb חסר ליד שני קובצי ה־EXE.");
        try
        {
            using var connection = Connect();
            var existing = connection.GetSchema("Tables").Rows.Cast<DataRow>()
                .Select(row => Convert.ToString(row["TABLE_NAME"]) ?? "")
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var table in Tables.Where(t => !existing.Contains(t)))
            {
                using var command = connection.CreateCommand();
                command.CommandText = $"CREATE TABLE [{table}] ([ID] TEXT(100) NOT NULL, [Payload] MEMO, [UpdatedAt] DATETIME, CONSTRAINT [PK_{table}] PRIMARY KEY ([ID]))";
                command.ExecuteNonQuery();
            }
        }
        catch (OleDbException error)
        {
            throw new InvalidOperationException("לא ניתן לפתוח את מסד הנתונים. ודא שקובץ Access אינו נעול וש־Microsoft 365 Access Runtime בגירסת 64 סיביות מותקן. " + error.Message, error);
        }
    }

    private static string CheckTable(string? table)
    {
        if (table == null || !Tables.Contains(table, StringComparer.Ordinal))
            throw new ArgumentException("טבלה לא מוכרת");
        return table;
    }

    public object[] List(string table)
    {
        table = CheckTable(table);
        using var connection = Connect();
        using var command = new OleDbCommand($"SELECT [ID], [Payload], [UpdatedAt] FROM [{table}]", connection);
        using var reader = command.ExecuteReader();
        var result = new List<object>();
        while (reader.Read())
            result.Add(new { id = reader.GetString(0), payload = JsonDocument.Parse(reader.GetString(1)).RootElement.Clone(),
                updatedAt = reader.GetDateTime(2).ToUniversalTime().ToString("O") });
        return result.ToArray();
    }

    public object? Get(string table, string id)
    {
        table = CheckTable(table);
        using var connection = Connect();
        using var command = new OleDbCommand($"SELECT [Payload] FROM [{table}] WHERE [ID] = ?", connection);
        command.Parameters.Add("@id", OleDbType.VarWChar).Value = id;
        var value = command.ExecuteScalar();
        return value == null || value == DBNull.Value ? null : JsonDocument.Parse((string)value).RootElement.Clone();
    }

    public object Save(string table, string id, JsonElement payload)
    {
        table = CheckTable(table);
        if (id.Length is < 1 or > 100 || payload.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("נתונים לא תקינים");
        using var connection = Connect();
        using var transaction = connection.BeginTransaction();
        try
        {
            if (Program.Role == "technician" && table != "FormNotes" && table != "Forms" && table != "FormEvents")
                throw new UnauthorizedAccessException("הטכנאי אינו מורשה לעדכן טבלה זו");
            if (table == "Forms") ValidateFormChange(connection, transaction, id, payload);
            using var update = new OleDbCommand($"UPDATE [{table}] SET [Payload] = ?, [UpdatedAt] = ? WHERE [ID] = ?", connection, transaction);
            update.Parameters.Add("@payload", OleDbType.LongVarWChar).Value = payload.GetRawText();
            update.Parameters.Add("@at", OleDbType.Date).Value = DateTime.UtcNow;
            update.Parameters.Add("@id", OleDbType.VarWChar).Value = id;
            if (update.ExecuteNonQuery() == 0)
            {
                if (Program.Role == "technician" && table == "Forms")
                    throw new UnauthorizedAccessException("רק המטיס יכול לפתוח טופס חדש");
                using var insert = new OleDbCommand($"INSERT INTO [{table}] ([ID], [Payload], [UpdatedAt]) VALUES (?, ?, ?)", connection, transaction);
                insert.Parameters.Add("@id", OleDbType.VarWChar).Value = id;
                insert.Parameters.Add("@payload", OleDbType.LongVarWChar).Value = payload.GetRawText();
                insert.Parameters.Add("@at", OleDbType.Date).Value = DateTime.UtcNow;
                insert.ExecuteNonQuery();
            }
            transaction.Commit();
            return new { id, savedAt = DateTime.UtcNow.ToString("O") };
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    private static void ValidateFormChange(OleDbConnection connection, OleDbTransaction transaction, string id, JsonElement next)
    {
        using var command = new OleDbCommand("SELECT [Payload] FROM [Forms] WHERE [ID] = ?", connection, transaction);
        command.Parameters.Add("@id", OleDbType.VarWChar).Value = id;
        var oldJson = command.ExecuteScalar() as string;
        if (oldJson == null) return;
        using var old = JsonDocument.Parse(oldJson);
        var previousStatus = old.RootElement.GetProperty("status").GetString();
        var nextStatus = next.GetProperty("status").GetString();
        if (previousStatus == "closed") throw new InvalidOperationException("טופס סגור אינו ניתן לעריכה");
        if (Program.Role == "technician" && previousStatus != nextStatus)
            throw new UnauthorizedAccessException("יש להגיש טופס דרך פעולת ההגשה");
        if (Program.Role == "technician" && previousStatus != "open")
            throw new InvalidOperationException("טופס שהוגש אינו ניתן לעריכה");
    }

    public object Transition(JsonElement args)
    {
        var id = args.GetProperty("id").GetString()!;
        var action = args.GetProperty("action").GetString();
        using var connection = Connect();
        using var transaction = connection.BeginTransaction();
        try
        {
            using var read = new OleDbCommand("SELECT [Payload] FROM [Forms] WHERE [ID] = ?", connection, transaction);
            read.Parameters.Add("@id", OleDbType.VarWChar).Value = id;
            var raw = read.ExecuteScalar() as string ?? throw new InvalidOperationException("הטופס לא נמצא");
            using var current = JsonDocument.Parse(raw);
            var data = current.RootElement.Deserialize<Dictionary<string, JsonElement>>()!;
            var status = data["status"].GetString();
            var target = action switch
            {
                "submit" when Program.Role == "technician" && status == "open" => "pendingReview",
                "reopen" when Program.Role == "metis" && status == "pendingReview" => "open",
                "close" when Program.Role == "metis" && status == "pendingReview" => "closed",
                _ => throw new InvalidOperationException("מעבר מצב אינו מורשה")
            };
            if (action == "submit" && (!data.TryGetValue("safetySignature", out var signed) || signed.GetString()?.Length < 100))
                throw new InvalidOperationException("חסרה חתימת בטיחות מטוס");
            data["status"] = JsonSerializer.SerializeToElement(target);
            data["updatedAt"] = JsonSerializer.SerializeToElement(DateTime.UtcNow.ToString("O"));
            using var update = new OleDbCommand("UPDATE [Forms] SET [Payload] = ?, [UpdatedAt] = ? WHERE [ID] = ?", connection, transaction);
            update.Parameters.Add("@payload", OleDbType.LongVarWChar).Value = JsonSerializer.Serialize(data);
            update.Parameters.Add("@at", OleDbType.Date).Value = DateTime.UtcNow;
            update.Parameters.Add("@id", OleDbType.VarWChar).Value = id;
            update.ExecuteNonQuery();
            transaction.Commit();
            return new { id, status = target };
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    public void Dispose() { }
}
