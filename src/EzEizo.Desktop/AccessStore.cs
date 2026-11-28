using System.Data;
using System.Data.OleDb;
using System.Security.Cryptography;
using System.Text.Json;

namespace EzEizo.Desktop;

internal sealed partial class AccessStore : IDisposable
{
    private static readonly string[] Tables =
    [
        "Users", "Squadrons", "Aircraft", "Locations", "Systems", "Components", "Forms",
        "FaultDetails", "KeyLoadDetails", "FormParticipants", "KeyLoadAircraft", "FormActions",
        "FormUnits", "FormTools", "FormMaterials", "FormInspections", "FormSignatures",
        "FormNotes", "AircraftConstants", "FormEvents", "ToolCatalog", "Attendance",
        "DutyAssignments", "EditLocks", "Metadata", "Issues", "KeyLoads", "Roles",
        "KeyHistory", "PersonalNumbers", "SystemCatalog", "ComponentCatalog", "Credentials"
    ];

    private readonly string databasePath;
    private string? currentUid;
    public bool IsAuthenticated => currentUid is not null;

    public AccessStore(string databasePath) => this.databasePath = databasePath;

    private OleDbConnection Connect()
    {
        var connection = new OleDbConnection($"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={databasePath};Persist Security Info=False;");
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
                command.CommandText = $"CREATE TABLE [{table}] ([ID] TEXT(100) NOT NULL, [Payload] MEMO, [UpdatedAt] DATETIME, [Version] TEXT(36), CONSTRAINT [PK_{table}] PRIMARY KEY ([ID]))";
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
        if (table == null || !Tables.Contains(table, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("טבלה לא מוכרת");
        return Tables.First(t => t.Equals(table, StringComparison.OrdinalIgnoreCase));
    }

    public object[] List(string table)
    {
        table = CheckTable(table);
        using var connection = Connect();
        using var command = new OleDbCommand($"SELECT [ID], [Payload], [Version] FROM [{table}]", connection);
        using var reader = command.ExecuteReader();
        var result = new List<object>();
        while (reader.Read())
            result.Add(new { id = reader.GetString(0), payload = JsonDocument.Parse(reader.GetString(1)).RootElement.Clone(),
                updatedAt = reader.GetString(2) });
        return result.ToArray();
    }

    public object? Get(string table, string id)
    {
        table = CheckTable(table);
        using var connection = Connect();
        using var command = new OleDbCommand($"SELECT [Payload], [Version] FROM [{table}] WHERE [ID] = ?", connection);
        command.Parameters.Add("@id", OleDbType.VarWChar).Value = id;
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        return new { id, payload = JsonDocument.Parse(reader.GetString(0)).RootElement.Clone(),
            updatedAt = reader.GetString(1) };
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
            if (Program.Role == "technician" && table is not ("FormNotes" or "Forms" or "FormEvents" or "Issues" or "KeyLoads" or "EditLocks"))
                throw new UnauthorizedAccessException("הטכנאי אינו מורשה לעדכן טבלה זו");
            if (table is "Forms" or "Issues" or "KeyLoads") ValidateFormChange(connection, transaction, table, id, payload);
            using var update = new OleDbCommand($"UPDATE [{table}] SET [Payload] = ?, [UpdatedAt] = ?, [Version] = ? WHERE [ID] = ?", connection, transaction);
            update.Parameters.Add("@payload", OleDbType.LongVarWChar).Value = payload.GetRawText();
            update.Parameters.Add("@at", OleDbType.Date).Value = DateTime.UtcNow;
            update.Parameters.Add("@version", OleDbType.VarWChar).Value = Guid.NewGuid().ToString("N");
            update.Parameters.Add("@id", OleDbType.VarWChar).Value = id;
            if (update.ExecuteNonQuery() == 0)
            {
                if (Program.Role == "technician" && table is "Forms" or "Issues" or "KeyLoads")
                    throw new UnauthorizedAccessException("רק המטיס יכול לפתוח טופס חדש");
                using var insert = new OleDbCommand($"INSERT INTO [{table}] ([ID], [Payload], [UpdatedAt], [Version]) VALUES (?, ?, ?, ?)", connection, transaction);
                insert.Parameters.Add("@id", OleDbType.VarWChar).Value = id;
                insert.Parameters.Add("@payload", OleDbType.LongVarWChar).Value = payload.GetRawText();
                insert.Parameters.Add("@at", OleDbType.Date).Value = DateTime.UtcNow;
                insert.Parameters.Add("@version", OleDbType.VarWChar).Value = Guid.NewGuid().ToString("N");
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

    private static void ValidateFormChange(OleDbConnection connection, OleDbTransaction transaction, string table, string id, JsonElement next)
    {
        using var command = new OleDbCommand($"SELECT [Payload] FROM [{table}] WHERE [ID] = ?", connection, transaction);
        command.Parameters.Add("@id", OleDbType.VarWChar).Value = id;
        var oldJson = command.ExecuteScalar() as string;
        if (oldJson == null) return;
        using var old = JsonDocument.Parse(oldJson);
        var previousStatus = old.RootElement.GetProperty("status").GetString();
        var nextStatus = next.GetProperty("status").GetString();
        if (previousStatus == "closed") throw new InvalidOperationException("טופס סגור אינו ניתן לעריכה");
        if (Program.Role == "technician" && previousStatus != nextStatus && !(previousStatus == "open" && nextStatus == "pendingReview"))
            throw new UnauthorizedAccessException("מעבר מצב אינו מורשה לטכנאי");
        if (Program.Role == "technician" && previousStatus != "open")
            throw new InvalidOperationException("טופס שהוגש אינו ניתן לעריכה");
    }

    public object Batch(JsonElement args)
    {
        var writes = args.GetProperty("writes").EnumerateArray().ToArray();
        using var connection = Connect();
        using var transaction = connection.BeginTransaction();
        try
        {
            foreach (var read in args.GetProperty("reads").EnumerateArray())
            {
                var table = CheckTable(read.GetProperty("table").GetString());
                var id = read.GetProperty("id").GetString();
                using var command = new OleDbCommand($"SELECT [Version] FROM [{table}] WHERE [ID] = ?", connection, transaction);
                command.Parameters.Add("@id", OleDbType.VarWChar).Value = id;
                var found = command.ExecuteScalar();
                var expected = read.TryGetProperty("updatedAt", out var version) && version.ValueKind == JsonValueKind.String ? version.GetString() : null;
                if (found == null && expected != null || found != null && expected == null ||
                    found != null && expected != null && (string)found != expected)
                    throw new InvalidOperationException("הנתונים השתנו במחשב אחר. רענן ונסה שוב.");
            }
            foreach (var write in writes)
            {
                var table = CheckTable(write.GetProperty("table").GetString());
                var id = write.GetProperty("id").GetString()!;
                var operation = write.GetProperty("operation").GetString();
                if (Program.Role == "technician" && table is not ("Issues" or "KeyLoads" or "EditLocks" or "FormNotes" or "FormEvents"))
                    throw new UnauthorizedAccessException("הטכנאי אינו מורשה לעדכן טבלה זו");
                if (operation == "delete")
                {
                    using var remove = new OleDbCommand($"DELETE FROM [{table}] WHERE [ID] = ?", connection, transaction);
                    remove.Parameters.Add("@id", OleDbType.VarWChar).Value = id;
                    remove.ExecuteNonQuery();
                    continue;
                }
                var payload = write.GetProperty("payload");
                if (table is "Issues" or "KeyLoads") ValidateFormChange(connection, transaction, table, id, payload);
                using var update = new OleDbCommand($"UPDATE [{table}] SET [Payload] = ?, [UpdatedAt] = ?, [Version] = ? WHERE [ID] = ?", connection, transaction);
                update.Parameters.Add("@payload", OleDbType.LongVarWChar).Value = payload.GetRawText();
                update.Parameters.Add("@at", OleDbType.Date).Value = DateTime.UtcNow;
                update.Parameters.Add("@version", OleDbType.VarWChar).Value = Guid.NewGuid().ToString("N");
                update.Parameters.Add("@id", OleDbType.VarWChar).Value = id;
                if (update.ExecuteNonQuery() == 0)
                {
                    if (Program.Role == "technician" && table is "Issues" or "KeyLoads")
                        throw new UnauthorizedAccessException("רק המטיס יכול לפתוח טופס חדש");
                    using var insert = new OleDbCommand($"INSERT INTO [{table}] ([ID], [Payload], [UpdatedAt], [Version]) VALUES (?, ?, ?, ?)", connection, transaction);
                    insert.Parameters.Add("@id", OleDbType.VarWChar).Value = id;
                    insert.Parameters.Add("@payload", OleDbType.LongVarWChar).Value = payload.GetRawText();
                    insert.Parameters.Add("@at", OleDbType.Date).Value = DateTime.UtcNow;
                    insert.Parameters.Add("@version", OleDbType.VarWChar).Value = Guid.NewGuid().ToString("N");
                    insert.ExecuteNonQuery();
                }
            }
            transaction.Commit();
            return new { saved = writes.Length };
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    public object Login(string email, string password)
    {
        // Imported users receive a new temporary password; Firebase never exposes their existing passwords.
        using var connection = Connect();
        using var command = new OleDbCommand("SELECT [ID], [Payload] FROM [Credentials]", connection);
        var credentials = new List<(string uid, string json)>();
        using (var reader = command.ExecuteReader())
            while (reader.Read()) credentials.Add((reader.GetString(0), reader.GetString(1)));
        if (credentials.Count == 0 && Program.Role == "metis")
        {
            if (string.IsNullOrWhiteSpace(email) || password.Length < 8)
                throw new ArgumentException("בהפעלה הראשונה יש להזין כתובת דוא״ל וסיסמה חדשה בת שמונה תווים לפחות");
            var created = CreateCredential(email, password);
            using var firstRole = JsonDocument.Parse(JsonSerializer.Serialize(new { role = "manager", active = true, email, name = "מטיס" }));
            Save("Roles", created, firstRole.RootElement);
            currentUid = created;
            return new { uid = created, email, name = "מטיס", role = "manager" };
        }
        foreach (var (uid, json) in credentials)
        {
            using var account = JsonDocument.Parse(json);
            var data = account.RootElement;
            if (!data.TryGetProperty("email", out var savedEmail) || !string.Equals(savedEmail.GetString(), email, StringComparison.OrdinalIgnoreCase)) continue;
            if (!data.TryGetProperty("passwordSalt", out var salt) || !data.TryGetProperty("passwordHash", out var hash)) break;
            var derived = Rfc2898DeriveBytes.Pbkdf2(password, Convert.FromBase64String(salt.GetString()!), 210_000, HashAlgorithmName.SHA256, 32);
            if (!CryptographicOperations.FixedTimeEquals(derived, Convert.FromBase64String(hash.GetString()!))) break;
            using var roleCommand = new OleDbCommand("SELECT [Payload] FROM [Roles] WHERE [ID] = ?", connection);
            roleCommand.Parameters.Add("@id", OleDbType.VarWChar).Value = uid;
            var roleJson = roleCommand.ExecuteScalar() as string;
            if (roleJson == null) break;
            using var roleRecord = JsonDocument.Parse(roleJson);
            var profile = roleRecord.RootElement;
            if (profile.TryGetProperty("active", out var active) && active.ValueKind == JsonValueKind.False) break;
            var role = profile.GetProperty("role").GetString();
            if (role != (Program.Role == "metis" ? "manager" : "technician")) break;
            currentUid = uid;
            return new { uid, email, name = profile.TryGetProperty("name", out var name) ? name.GetString() : "", role };
        }
        throw new UnauthorizedAccessException("פרטי הכניסה אינם נכונים או שהחשבון אינו מורשה ליישום זה");
    }

    public object RegisterUser(string email, string password)
    {
        RequireManager();
        if (string.IsNullOrWhiteSpace(email) || password.Length < 8) throw new ArgumentException("נדרשת כתובת תקינה וסיסמה בת שמונה תווים לפחות");
        return new { uid = CreateCredential(email, password) };
    }

    private string CreateCredential(string email, string password, string? uid = null)
    {
        uid ??= Guid.NewGuid().ToString("N");
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, 210_000, HashAlgorithmName.SHA256, 32);
        using var payload = JsonDocument.Parse(JsonSerializer.Serialize(new { email = email.Trim(), passwordSalt = Convert.ToBase64String(salt), passwordHash = Convert.ToBase64String(hash) }));
        Save("Credentials", uid, payload.RootElement);
        return uid;
    }

    private void RequireManager()
    {
        if (Program.Role != "metis" || currentUid == null) throw new UnauthorizedAccessException("נדרשת כניסת מטיס");
    }

    public object Logout()
    {
        currentUid = null;
        return new { success = true };
    }

    public object ResetPassword(string uid)
    {
        RequireManager();
        var account = Get("Credentials", uid);
        if (account == null) throw new ArgumentException("משתמש לא נמצא");
        using var source = JsonDocument.Parse(JsonSerializer.Serialize(account));
        var email = source.RootElement.GetProperty("payload").GetProperty("email").GetString()!;
        var temporary = RandomNumberGenerator.GetInt32(10_000_000, 100_000_000).ToString();
        CreateCredential(email, temporary, uid);
        var role = Get("Roles", uid);
        if (role != null)
        {
            using var document = JsonDocument.Parse(JsonSerializer.Serialize(role));
            var fields = document.RootElement.GetProperty("payload").Deserialize<Dictionary<string, JsonElement>>()!;
            fields["passwordResetRequired"] = JsonSerializer.SerializeToElement(true);
            fields["passwordResetAt"] = JsonSerializer.SerializeToElement(DateTime.UtcNow.ToString("O"));
            using var updated = JsonDocument.Parse(JsonSerializer.Serialize(fields));
            Save("Roles", uid, updated.RootElement);
        }
        return new { temporaryPassword = temporary };
    }

    public object ChangePassword(string password)
    {
        if (currentUid == null || password.Length < 8) throw new UnauthorizedAccessException("יש להתחבר ולבחור סיסמה בת שמונה תווים לפחות");
        var account = Get("Credentials", currentUid)!;
        using var source = JsonDocument.Parse(JsonSerializer.Serialize(account));
        var email = source.RootElement.GetProperty("payload").GetProperty("email").GetString()!;
        CreateCredential(email, password, currentUid);
        var role = Get("Roles", currentUid)!;
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(role));
        var fields = document.RootElement.GetProperty("payload").Deserialize<Dictionary<string, JsonElement>>()!;
        fields["passwordResetRequired"] = JsonSerializer.SerializeToElement(false);
        using var updated = JsonDocument.Parse(JsonSerializer.Serialize(fields));
        Save("Roles", currentUid, updated.RootElement);
        return new { success = true };
    }

    public object DeleteUser(string uid)
    {
        RequireManager();
        using var connection = Connect();
        using var transaction = connection.BeginTransaction();
        foreach (var table in new[] { "Credentials", "Roles" })
        {
            using var command = new OleDbCommand($"DELETE FROM [{table}] WHERE [ID] = ?", connection, transaction);
            command.Parameters.Add("@id", OleDbType.VarWChar).Value = uid;
            command.ExecuteNonQuery();
        }
        transaction.Commit();
        return new { success = true };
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
            using var update = new OleDbCommand("UPDATE [Forms] SET [Payload] = ?, [UpdatedAt] = ?, [Version] = ? WHERE [ID] = ?", connection, transaction);
            update.Parameters.Add("@payload", OleDbType.LongVarWChar).Value = JsonSerializer.Serialize(data);
            update.Parameters.Add("@at", OleDbType.Date).Value = DateTime.UtcNow;
            update.Parameters.Add("@version", OleDbType.VarWChar).Value = Guid.NewGuid().ToString("N");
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
