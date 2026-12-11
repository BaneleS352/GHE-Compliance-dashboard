using Tests.Support;
using Backend.Database;
using Backend.Integrations;
using Backend.Security;
using Backend.Services;
using Npgsql;

namespace Tests.Integration;

/// <summary>
/// Attachment authorization and lifecycle contracts: owner-only upload/delete,
/// organization and department scope, review locks, legacy-reference guards,
/// durable cleanup enqueue, and download bytes. Storage is a deterministic fake
/// (Azurite is not required for these rules).
/// </summary>
[Category("Integration")]
[Category("Database")]
public sealed class FileServiceTests : PostgresFixture
{
    private const long OrgId = 96501;
    private const long OtherOrgId = 96502;
    private const long DepartmentId = 96601;
    private const long OwnerId = 96701;
    private const long PeerId = 96702;
    private const long ApproverId = 96703;
    private const long AdminId = 96704;
    private const long OtherOrgUserId = 96705;
    private const string DraftId = "GHE-2026-700001";
    private const string PendingId = "GHE-2026-700002";

    private readonly FakeStorage _storage = new();

    protected override string DatabaseName => "ghe_dotnet_files";

    [OneTimeSetUp]
    public async Task SeedAsync()
    {
        await ExecuteAsync("""
            INSERT INTO "Organization" (id, name, "shortCode", "updatedAt")
            VALUES (96501, 'Files Org', 'FO', now()), (96502, 'Other Files Org', 'FO2', now());
            INSERT INTO "Department" (id, "organizationId", name, "updatedAt")
            VALUES (96601, 96501, 'Marketing', now());
            INSERT INTO "User" (id, name, email, role, "teamMemberNumber", position,
                                "organizationId", "departmentId", "managerId", "isActive", "updatedAt")
            VALUES
                (96701, 'File Owner', 'file.owner@verify.test', 'teamMember', 'FO-1', 'Analyst', 96501, 96601, 96703, true, now()),
                (96702, 'File Peer', 'file.peer@verify.test', 'teamMember', 'FO-2', 'Analyst', 96501, 96601, 96703, true, now()),
                (96703, 'File Approver', 'file.approver@verify.test', 'approver', 'FO-3', 'Line Manager', 96501, 96601, NULL, true, now()),
                (96704, 'File Admin', 'file.admin@verify.test', 'admin', 'FO-4', 'Administrator', 96501, 96601, NULL, true, now()),
                (96705, 'Other Org User', 'file.other@verify.test', 'teamMember', 'FO2-1', 'Analyst', 96502, NULL, NULL, true, now());
            """);
    }

    [SetUp]
    public async Task ResetDeclarationsAsync()
    {
        _storage.Reset();
        await ExecuteAsync("""
            DELETE FROM "DeclarationFile";
            DELETE FROM "UploadedFile";
            DELETE FROM "Declaration";
            DELETE FROM "AttachmentCleanupOutbox";
            INSERT INTO "Declaration" (id, type, value, status, priority, "organizationId",
                                       "declarerUserId", "eventDate", "submittedAt", "updatedAt")
            VALUES ('GHE-2026-700001', 'Gift', 100, 'Draft', 'Low', 96501, 96701, now(), now(), now()),
                   ('GHE-2026-700002', 'Gift', 100, 'Pending', 'Low', 96501, 96701, now(), now(), now());
            INSERT INTO "DeclarationSnapshot" ("declarationPk", "declarerName", "employeeNumber",
                                               "positionTitle", department, "managerDisplayName")
            SELECT "declarationPk", 'File Owner', 'FO-1', 'Analyst', 'Marketing', 'File Approver'
            FROM "Declaration";
            """);
    }

    private FileService Files() => new(DataSource, _storage);

    [Test]
    public async Task Upload_to_own_draft_persists_metadata_and_audit()
    {
        var file = await Files().UploadAsync(
            Owner(), Upload(DraftId, "evidence.txt", "text/plain"), CancellationToken.None);

        var audits = await CountAsync(
            """SELECT count(*) FROM "DeclarationAuditEvent" WHERE action = 'evidence_added' AND "declarationPk" = $1""",
            await CurrentDeclarationPkAsync());
        Assert.Multiple(() =>
        {
            Assert.That(file.Name, Is.EqualTo("evidence.txt"));
            Assert.That(file.Type, Is.EqualTo("text/plain"));
            Assert.That(file.Url, Is.EqualTo($"/api/files/{file.Id}"));
            Assert.That(audits, Is.EqualTo(1));
            Assert.That(_storage.Uploaded, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task Upload_to_another_users_draft_is_forbidden()
    {
        var error = Assert.ThrowsAsync<DomainException>(() =>
            Files().UploadAsync(Peer(), Upload(DraftId, "evidence.txt", "text/plain"), CancellationToken.None));
        Assert.That(error!.StatusCode, Is.EqualTo(403));
    }

    [Test]
    public async Task Upload_to_a_reviewed_declaration_is_rejected()
    {
        var error = Assert.ThrowsAsync<DomainException>(() =>
            Files().UploadAsync(Owner(), Upload(PendingId, "evidence.txt", "text/plain"), CancellationToken.None));
        Assert.That(error!.StatusCode, Is.EqualTo(400));
        Assert.That(error.Message, Does.Contain("draft or returned"));
    }

    [TestCase("malware.exe", "application/octet-stream")]
    [TestCase("evidence.txt", "application/pdf")]
    public async Task Upload_rejects_unsupported_extension_or_mime(string fileName, string mimeType)
    {
        var error = Assert.ThrowsAsync<DomainException>(() =>
            Files().UploadAsync(Owner(), Upload(DraftId, fileName, mimeType), CancellationToken.None));
        Assert.That(error!.ErrorCode, Is.EqualTo("unsupported_file_type"));
    }

    [Test]
    public async Task Delete_own_file_enqueues_cleanup()
    {
        var file = await Files().UploadAsync(
            Owner(), Upload(DraftId, "evidence.txt", "text/plain"), CancellationToken.None);
        await Files().DeleteAsync(Owner(), file.Id, CancellationToken.None);

        var uploaded = await CountAsync("""SELECT count(*) FROM "UploadedFile" """);
        var queued = await CountAsync("""SELECT count(*) FROM "AttachmentCleanupOutbox" """);
        var audits = await CountAsync(
            """SELECT count(*) FROM "DeclarationAuditEvent" WHERE action = 'evidence_removed' AND "declarationPk" = $1""",
            await CurrentDeclarationPkAsync());
        Assert.Multiple(() =>
        {
            Assert.That(uploaded, Is.Zero);
            Assert.That(queued, Is.EqualTo(1));
            Assert.That(audits, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Delete_by_a_reviewer_is_forbidden()
    {
        var file = await Files().UploadAsync(
            Owner(), Upload(DraftId, "evidence.txt", "text/plain"), CancellationToken.None);
        var error = Assert.ThrowsAsync<DomainException>(() =>
            Files().DeleteAsync(Approver(), file.Id, CancellationToken.None));
        Assert.That(error!.ErrorCode, Is.EqualTo("not_owner"));
    }

    [Test]
    public async Task Delete_is_locked_after_submission()
    {
        var file = await Files().UploadAsync(
            Owner(), Upload(DraftId, "evidence.txt", "text/plain"), CancellationToken.None);
        await ExecuteAsync("""UPDATE "Declaration" SET status = 'Pending' WHERE id = 'GHE-2026-700001'""");

        var error = Assert.ThrowsAsync<DomainException>(() =>
            Files().DeleteAsync(Owner(), file.Id, CancellationToken.None));
        Assert.That(error!.ErrorCode, Is.EqualTo("locked_declaration"));
        Assert.That(error.Message, Does.Contain("locked during review"));
    }

    [Test]
    public async Task Delete_with_a_legacy_storage_reference_requires_migration()
    {
        var fileId = await InsertLegacyFileAsync("uploads/0123456789abcdef0123456789abcdef.txt");
        var error = Assert.ThrowsAsync<DomainException>(() =>
            Files().DeleteAsync(Owner(), fileId, CancellationToken.None));
        Assert.That(error!.StatusCode, Is.EqualTo(503));
        Assert.That(error.ErrorCode, Is.EqualTo("legacy_attachment_reference"));
    }

    [Test]
    public async Task Download_returns_owner_bytes_and_denies_other_users()
    {
        var file = await Files().UploadAsync(
            Owner(), Upload(DraftId, "evidence.txt", "text/plain", "hello evidence"), CancellationToken.None);

        var downloaded = await Files().DownloadAsync(Owner(), file.Id, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(downloaded, Is.Not.Null);
            Assert.That(System.Text.Encoding.UTF8.GetString(downloaded!.Content), Is.EqualTo("hello evidence"));
            Assert.That(downloaded.FileName, Is.EqualTo("evidence.txt"));
        });

        var error = Assert.ThrowsAsync<DomainException>(() =>
            Files().DownloadAsync(Peer(), file.Id, CancellationToken.None));
        Assert.That(error!.StatusCode, Is.EqualTo(403));
    }

    [Test]
    public async Task Admin_can_download_another_users_evidence()
    {
        var file = await Files().UploadAsync(
            Owner(), Upload(DraftId, "evidence.txt", "text/plain", "admin read"), CancellationToken.None);
        var downloaded = await Files().DownloadAsync(Admin(), file.Id, CancellationToken.None);
        Assert.That(downloaded, Is.Not.Null);
    }

    [Test]
    public async Task Download_of_a_legacy_reference_is_not_found()
    {
        var fileId = await InsertLegacyFileAsync("uploads/0123456789abcdef0123456789abcdef.txt");
        var error = Assert.ThrowsAsync<DomainException>(() =>
            Files().DownloadAsync(Owner(), fileId, CancellationToken.None));
        Assert.That(error!.ErrorCode, Is.EqualTo("legacy_storage_reference"));
    }

    /// <summary>Audit rows intentionally survive declaration deletion, so
    /// assertions are scoped to the declaration created by the current test.</summary>
    private async Task<long> CurrentDeclarationPkAsync() =>
        Convert.ToInt64(await ScalarAsync(
            """SELECT "declarationPk" FROM "Declaration" WHERE id = 'GHE-2026-700001'"""));

    private async Task<long> InsertLegacyFileAsync(string storageReference)
    {
        return Convert.ToInt64(await ScalarAsync("""
            WITH file AS (
                INSERT INTO "UploadedFile" ("originalName", "mimeType", size, "storageReference", "uploadedAt")
                VALUES ('legacy.txt', 'text/plain', 4, $1, now()) RETURNING id
            ), link AS (
                INSERT INTO "DeclarationFile" ("declarationPk", "fileId")
                SELECT (SELECT "declarationPk" FROM "Declaration" WHERE id = 'GHE-2026-700001'), id FROM file
            )
            SELECT id FROM file
            """, storageReference));
    }

    private static FileService.UploadInput Upload(
        string declarationId, string fileName, string mimeType, string content = "evidence") =>
        new(System.Text.Encoding.UTF8.GetBytes(content), fileName, mimeType, declarationId);

    private static CurrentUser User(long id, string role, string position = "Analyst") => new()
    {
        Id = id,
        Name = $"User {id}",
        Email = $"user{id}@verify.test",
        Role = role,
        IsActive = true,
        IsAdmin = role == "admin",
        OrganizationId = (id == OtherOrgUserId ? OtherOrgId : OrgId)
            .ToString(System.Globalization.CultureInfo.InvariantCulture),
        Department = "Marketing",
        Position = position,
    };

    private static CurrentUser Owner() => User(OwnerId, "teamMember");
    private static CurrentUser Peer() => User(PeerId, "teamMember");
    private static CurrentUser Approver() => User(ApproverId, "approver", "Line Manager");
    private static CurrentUser Admin() => User(AdminId, "admin");

    private sealed class FakeStorage : IAttachmentStorage
    {
        private readonly Dictionary<string, byte[]> _blobs = new(StringComparer.Ordinal);

        public List<string> Uploaded { get; } = [];

        public void Reset()
        {
            Uploaded.Clear();
            _blobs.Clear();
        }

        public Task<string> UploadAsync(byte[] content, CancellationToken cancellationToken)
        {
            var reference = "azurite:" + Guid.NewGuid().ToString("N");
            _blobs[reference] = content;
            Uploaded.Add(reference);
            return Task.FromResult(reference);
        }

        public Task<byte[]?> ReadAsync(string storageReference, CancellationToken cancellationToken) =>
            Task.FromResult(_blobs.TryGetValue(storageReference, out var bytes) ? bytes : null);

        public Task<bool> DeleteAsync(string storageReference, CancellationToken cancellationToken) =>
            Task.FromResult(_blobs.Remove(storageReference));
    }
}
