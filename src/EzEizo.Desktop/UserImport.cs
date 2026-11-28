using System.Data.OleDb;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text.Json;

namespace EzEizo.Desktop;

internal sealed partial class AccessStore
{
    // This accepts a local export of Firebase role profiles. No passwords or live records
    // are stored in the repository. Each newly imported user gets a one-time password.
    public object ImportUsers(JsonElement records)
    {
        RequireManager();
        if (records.ValueKind != JsonValueKind.Array || records.GetArrayLength() is < 1 or > 500)
            throw new ArgumentException("יש לבחור קובץ JSON עם 1 עד 500 משתמשים");

        using var connection = Connect();
        using var transaction = connection.BeginTransaction();
        try
        {
            var existingEmails = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using (var command = new OleDbCommand("SELECT [ID], [Payload] FROM [Credentials]", connection, transaction))
            using (var reader = command.ExecuteReader())
                while (reader.Read())
                {
                    using var credential = JsonDocument.Parse(reader.GetString(1));
                    existingEmails[credential.RootElement.GetProperty("email").GetString()!] = reader.GetString(0);
                }
            var existingNumbers = new Dictionary<string, string>(StringComparer.Ordinal);
            using (var command = new OleDbCommand("SELECT [ID], [Payload] FROM [PersonalNumbers]", connection, transaction))
            using (var reader = command.ExecuteReader())
                while (reader.Read())
                {
                    using var mapping = JsonDocument.Parse(reader.GetString(1));
                    existingNumbers[reader.GetString(0)] = mapping.RootElement.TryGetProperty("uid", out var uid) ? uid.GetString() ?? "" : "";
                }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenNumbers = new HashSet<string>(StringComparer.Ordinal);
            var generated = new List<object>();
            var imported = 0;
            foreach (var user in records.EnumerateArray())
            {
                if (user.ValueKind != JsonValueKind.Object) throw new ArgumentException("רשומת משתמש אינה תקינה");
                var email = Read(user, "email").Trim();
                var role = Read(user, "role");
                var firstName = Read(user, "firstName").Trim();
                var lastName = Read(user, "lastName").Trim();
                var name = Read(user, "name").Trim();
                if (name.Length == 0) name = (firstName + " " + lastName).Trim();
                var number = Read(user, "personalNumber").Trim();
                if (!MailAddress.TryCreate(email, out var address) || !string.Equals(address.Address, email, StringComparison.OrdinalIgnoreCase)
                    || role is not ("manager" or "technician") || name.Length is < 1 or > 160 || !seen.Add(email)
                    || number.Length != 7 || number[0] == '0' || !number.All(char.IsAsciiDigit) || !seenNumbers.Add(number))
                    throw new ArgumentException("כתובת, תפקיד או שם לא תקינים, או שהכתובת מופיעה פעמיים: " + email);
                var selfByEmail = existingEmails.TryGetValue(email, out var existingUid);
                var selfByNumber = existingNumbers.TryGetValue(number, out var existingNumberUid);
                var self = (selfByEmail && existingUid == currentUid) || (selfByNumber && existingNumberUid == currentUid);
                if ((selfByEmail && existingUid != currentUid) || (selfByNumber && existingNumberUid != currentUid))
                    throw new ArgumentException("הכתובת או המספר האישי כבר משויכים למשתמש אחר: " + email);
                if (selfByEmail && !selfByNumber)
                    throw new ArgumentException("לא ניתן לשנות את המספר האישי של המשתמש המחובר: " + number);
                if (selfByEmail && selfByNumber && existingUid != existingNumberUid)
                    throw new ArgumentException("הכתובת והמספר האישי משויכים למשתמשים שונים: " + email);
                if (!self && existingUid != null) throw new ArgumentException("משתמש כבר קיים: " + email);
                if (!self && selfByNumber) throw new ArgumentException("מספר אישי לא תקין או כבר קיים: " + number);
                var uid = self ? currentUid! : Read(user, "uid").Trim();
                if (uid.Length == 0) uid = Guid.NewGuid().ToString("N");
                if (uid.Length > 100 || uid.IndexOfAny(['/', '\\']) >= 0) throw new ArgumentException("מזהה משתמש לא תקין");
                if (self && role != "manager") throw new ArgumentException("לא ניתן לשנות את תפקיד המטיס המחובר");
                if (!self)
                {
                    using var exists = new OleDbCommand("SELECT COUNT(*) FROM [Roles] WHERE [ID] = ?", connection, transaction);
                    exists.Parameters.Add("@id", OleDbType.VarWChar).Value = uid;
                    if (Convert.ToInt32(exists.ExecuteScalar()) != 0) throw new ArgumentException("מזהה משתמש כבר קיים: " + uid);
                }

                var profile = new Dictionary<string, object?>
                {
                    ["role"] = role, ["email"] = email, ["name"] = name,
                    ["firstName"] = firstName, ["lastName"] = lastName, ["personalNumber"] = number,
                    ["workStage"] = Read(user, "workStage"), ["department"] = Read(user, "department"),
                    ["serviceType"] = Read(user, "serviceType"), ["rank"] = Read(user, "rank"),
                    ["license"] = Read(user, "license", "אין"), ["magatCertified"] = ReadBool(user, "magatCertified"),
                    ["active"] = ReadBool(user, "active", true), ["createdAt"] = Read(user, "createdAt", DateTime.UtcNow.ToString("O"))
                };
                if (!self)
                {
                    var temporary = RandomNumberGenerator.GetInt32(1_000_000, 10_000_000).ToString();
                    var salt = RandomNumberGenerator.GetBytes(16);
                    var hash = Rfc2898DeriveBytes.Pbkdf2(temporary, salt, 210_000, HashAlgorithmName.SHA256, 32);
                    var credentials = new { email, personalNumber = number, passwordSalt = Convert.ToBase64String(salt), passwordHash = Convert.ToBase64String(hash) };
                    InsertImportedRow(connection, transaction, "Credentials", uid, JsonSerializer.Serialize(credentials));
                    profile["passwordResetRequired"] = true;
                    profile["passwordResetAt"] = DateTime.UtcNow.ToString("O");
                    InsertImportedRow(connection, transaction, "Roles", uid, JsonSerializer.Serialize(profile));
                    generated.Add(new { personalNumber = number, name, temporaryPassword = temporary });
                }
                else
                {
                    // Preserve the bootstrap manager's existing password and local UID.
                    using var update = new OleDbCommand("UPDATE [Roles] SET [Payload] = ?, [UpdatedAt] = ?, [Version] = ? WHERE [ID] = ?", connection, transaction);
                    update.Parameters.Add("@payload", OleDbType.LongVarWChar).Value = JsonSerializer.Serialize(profile);
                    update.Parameters.Add("@at", OleDbType.Date).Value = DateTime.UtcNow;
                    update.Parameters.Add("@version", OleDbType.VarWChar).Value = Guid.NewGuid().ToString("N");
                    update.Parameters.Add("@id", OleDbType.VarWChar).Value = uid;
                    update.ExecuteNonQuery();
                }
                if (!selfByNumber)
                    InsertImportedRow(connection, transaction, "PersonalNumbers", number, JsonSerializer.Serialize(new { uid }));
                existingNumbers[number] = uid;
                existingEmails[email] = uid;
                imported++;
            }
            transaction.Commit();
            return new { imported, temporaryCredentials = generated };
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    private static void InsertImportedRow(OleDbConnection connection, OleDbTransaction transaction, string table, string id, string payload)
    {
        using var insert = new OleDbCommand($"INSERT INTO [{table}] ([ID], [Payload], [UpdatedAt], [Version]) VALUES (?, ?, ?, ?)", connection, transaction);
        insert.Parameters.Add("@id", OleDbType.VarWChar).Value = id;
        insert.Parameters.Add("@payload", OleDbType.LongVarWChar).Value = payload;
        insert.Parameters.Add("@at", OleDbType.Date).Value = DateTime.UtcNow;
        insert.Parameters.Add("@version", OleDbType.VarWChar).Value = Guid.NewGuid().ToString("N");
        insert.ExecuteNonQuery();
    }

    private static string Read(JsonElement record, string key, string fallback = "") =>
        record.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? fallback : fallback;

    private static bool ReadBool(JsonElement record, string key, bool fallback = false) =>
        record.TryGetProperty(key, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : fallback;
}
