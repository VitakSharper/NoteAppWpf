using System.IO;
using ICSharpCode.SharpZipLib.Zip;
using Microsoft.Data.SqlClient;
using NoteApp.Services;

namespace NoteApp.Tests.Data;

// "Backup now" end to end on SQL Server: DacFx exports the BACPAC, which ends up alone in an
// AES zip that only the password opens. The one part of the app no other test reaches, and the
// one most likely to break with a DacFx or runtime upgrade.
public class BackupServiceTests(SqlServerDatabase database) : IClassFixture<SqlServerDatabase>, IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "NoteApp.Tests", $"backup-{Guid.NewGuid()}");

    [SqlServerFact]
    public async Task A_backup_is_a_password_protected_zip_holding_the_bacpac()
    {
        var name = new SqlConnectionStringBuilder(database.ConnectionString).InitialCatalog;
        var service = new BackupService(database.ConnectionString, name);

        var zipPath = (await service.ExportAsync("backup-pw", _folder)).Unwrap();

        Assert.True(File.Exists(zipPath));
        var folder = Path.GetDirectoryName(zipPath)!;
        Assert.Equal([zipPath], Directory.GetFiles(folder)); // the intermediate .bacpac is gone

        using var zip = new ZipFile(zipPath) { Password = "backup-pw" };
        var entry = Assert.Single(zip.Cast<ZipEntry>());
        Assert.EndsWith(".bacpac", entry.Name);
        Assert.True(entry.IsCrypted);
        Assert.True(entry.Size > 0);
        using (var stream = zip.GetInputStream(entry))
            Assert.NotEqual(-1, stream.ReadByte());

        using var wrong = new ZipFile(zipPath) { Password = "wrong" };
        Assert.ThrowsAny<Exception>(() => wrong.GetInputStream(wrong.Cast<ZipEntry>().Single()).ReadByte());
    }

    public void Dispose()
    {
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }
}
