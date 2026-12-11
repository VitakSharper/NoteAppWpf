using System.Security.Cryptography;
using NoteApp.Domain.Models;
using NoteApp.Services;
using static NoteApp.Domain.Models.ChecklistItemState;

namespace NoteApp.Tests.Services;

public class EncryptionServiceTests
{
    [Fact]
    public void RoundTrip_PreservesEveryBlockKind_PlainTextIncluded()
    {
        var blocks = SampleBlocks();

        var encrypted = EncryptionService.EncryptBlocks(blocks, "s3cret");
        var decrypted = EncryptionService.DecryptBlocks(encrypted, "s3cret");

        Assert.Equal(6, decrypted.Count);
        Assert.Equal(blocks.Select(b => b.Id), decrypted.Select(b => b.Id));

        var text = Assert.IsType<NoteBlock.Text>(decrypted[0]);
        Assert.Equal("<rich/>", text.RichText);
        Assert.Equal("plain text", text.PlainText);

        var file = Assert.IsType<NoteBlock.File>(decrypted[1]);
        Assert.Equal([1, 2, 3], file.Data);
        Assert.Equal(3, file.SizeBytes);

        var link = Assert.IsType<NoteBlock.Link>(decrypted[2]);
        Assert.Equal("https://example.com/page", link.Url.ToString());

        var checklist = Assert.IsType<NoteBlock.Checklist>(decrypted[3]);
        Assert.Equal(["buy milk", "call the bank", "pay rent"], checklist.Items.Select(i => i.Text));
        Assert.Equal([Done, Todo, InProgress], checklist.Items.Select(i => i.State));
        Assert.Equal(["", "", "before the 5th\nby transfer"], checklist.Items.Select(i => i.Note));

        var secret = Assert.IsType<NoteBlock.Secret>(decrypted[4]);
        Assert.Equal(" p@ss word ", secret.Password);
        Assert.Equal("https://support.example.com/", secret.Url);

        Assert.Equal("SELECT *\n\tFROM Notes  ", Assert.IsType<NoteBlock.Code>(decrypted[5]).Content);
    }

    // Notes encrypted before checklists existed hold no such block: the reader must
    // still handle the three older types on their own.
    [Fact]
    public void RoundTrip_OfTheOlderBlockKindsAloneStillWorks()
    {
        IReadOnlyList<NoteBlock> blocks =
        [
            new NoteBlock.Text("<rich/>", "plain") { SortOrder = 0 },
            new NoteBlock.Link(Url("https://example.com/page"), "example") { SortOrder = 1 }
        ];

        var decrypted = EncryptionService.DecryptBlocks(EncryptionService.EncryptBlocks(blocks, "pw"), "pw");

        Assert.Equal(2, decrypted.Count);
        Assert.IsType<NoteBlock.Text>(decrypted[0]);
        Assert.IsType<NoteBlock.Link>(decrypted[1]);
    }

    [Fact]
    public void Decrypt_WithTheWrongPassword_Throws()
    {
        var encrypted = EncryptionService.EncryptBlocks(SampleBlocks(), "right");

        // AesGcm raises AuthenticationTagMismatchException, a CryptographicException subtype —
        // which is exactly what NoteService.UnlockNoteAsync catches to report "Wrong password".
        Assert.ThrowsAny<CryptographicException>(() => EncryptionService.DecryptBlocks(encrypted, "wrong"));
    }

    [Fact]
    public void Decrypt_TamperedCiphertext_Throws()
    {
        var encrypted = EncryptionService.EncryptBlocks(SampleBlocks(), "pw");
        encrypted[^1] ^= 0xFF;

        Assert.ThrowsAny<CryptographicException>(() => EncryptionService.DecryptBlocks(encrypted, "pw"));
    }

    [Fact]
    public void Decrypt_PayloadShorterThanTheHeader_Throws() =>
        Assert.Throws<CryptographicException>(() => EncryptionService.DecryptBlocks(new byte[10], "pw"));

    // --- Format 2 (marker + iteration count) and the notes written before it ---

    [Fact]
    public void Encrypt_WritesTheCurrentFormatWithItsIterationCount()
    {
        var encrypted = EncryptionService.EncryptBlocks(SampleBlocks(), "pw");

        Assert.Equal("NAE2"u8.ToArray(), encrypted[..4]);
        Assert.Equal(EncryptionService.Iterations, BitConverter.ToInt32(encrypted, 4));
        Assert.Equal(2, EncryptionService.FormatOf(encrypted));
        Assert.True(EncryptionService.Iterations >= 600_000);
    }

    // Built here exactly as releases up to 1.2 did it, independently of EncryptionService:
    // [salt][nonce][tag][ciphertext], PBKDF2-SHA256 at 100 000 iterations over the password string.
    [Fact]
    public void A_note_encrypted_by_an_older_release_still_opens()
    {
        var blocks = SampleBlocks();
        var json = System.Text.Encoding.UTF8.GetBytes(EncryptionService.BlocksToJson(blocks));
        var salt = RandomNumberGenerator.GetBytes(16);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var tag = new byte[16];
        var cipherText = new byte[json.Length];
        using (var aes = new AesGcm(Rfc2898DeriveBytes.Pbkdf2("pässwörd", salt, 100_000, HashAlgorithmName.SHA256, 32), 16))
            aes.Encrypt(nonce, json, cipherText, tag);
        byte[] legacy = [.. salt, .. nonce, .. tag, .. cipherText];

        var decrypted = EncryptionService.DecryptBlocks(legacy, "pässwörd");

        Assert.Equal(1, EncryptionService.FormatOf(legacy));
        Assert.Equal(blocks.Select(b => b.Id), decrypted.Select(b => b.Id));
        Assert.ThrowsAny<CryptographicException>(() => EncryptionService.DecryptBlocks(legacy, "wrong"));
    }

    // The count is authenticated: lowering it to speed up a guess breaks the payload.
    [Fact]
    public void A_tampered_iteration_count_is_refused()
    {
        var encrypted = EncryptionService.EncryptBlocks(SampleBlocks(), "pw");
        BitConverter.GetBytes(1_000).CopyTo(encrypted, 4);

        Assert.ThrowsAny<CryptographicException>(() => EncryptionService.DecryptBlocks(encrypted, "pw"));
    }

    // A count far beyond any real one is not run (minutes of hashing before failing).
    [Fact]
    public void An_absurd_iteration_count_is_not_run()
    {
        var encrypted = EncryptionService.EncryptBlocks(SampleBlocks(), "pw");
        BitConverter.GetBytes(int.MaxValue).CopyTo(encrypted, 4);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.ThrowsAny<CryptographicException>(() => EncryptionService.DecryptBlocks(encrypted, "pw"));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void Encrypt_UsesFreshSaltAndNonce_SoIdenticalInputDiffers()
    {
        var blocks = SampleBlocks();

        var first = EncryptionService.EncryptBlocks(blocks, "pw");
        var second = EncryptionService.EncryptBlocks(blocks, "pw");

        Assert.NotEqual(first, second);
    }
}
