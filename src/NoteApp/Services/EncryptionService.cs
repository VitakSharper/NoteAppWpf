using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NoteApp.Domain.Models;
using NoteApp.Domain.ValueObjects;

namespace NoteApp.Services;

// AES-256-GCM under a PBKDF2-HMAC-SHA256 key. Two payload formats:
//   2 (written now): "NAE2" · iteration count (int32, little-endian) · salt · nonce · tag · ciphertext,
//     the first 8 bytes authenticated with the ciphertext (GCM associated data);
//   1 (before):      salt · nonce · tag · ciphertext, 100 000 iterations, no marker.
// Both are read; a note's next save writes format 2, so old notes upgrade as they are edited
// (versions keep the format they were saved in). The count travels with the payload, so it can
// be raised again later without another format.
public static class EncryptionService
{
    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int KeySize = 32;
    private const int HeaderSize = SaltSize + NonceSize + TagSize; // 44 bytes

    // OWASP's figure for PBKDF2-HMAC-SHA256 (2023). About a quarter of a second: hence NoteService
    // derives keys off the UI thread.
    public const int Iterations = 600_000;
    internal const int LegacyIterations = 100_000;
    // A hand-edited count must not freeze the app for minutes before failing.
    private const int MaxIterations = 10_000_000;

    private static ReadOnlySpan<byte> Marker => "NAE2"u8;
    private const int PrefixSize = 8; // marker + iteration count

    public static byte[] EncryptBlocks(IReadOnlyList<NoteBlock> blocks, string password)
    {
        var json = BlocksToJson(blocks);
        var plainBytes = Encoding.UTF8.GetBytes(json);
        return Encrypt(plainBytes, password);
    }

    public static IReadOnlyList<NoteBlock> DecryptBlocks(byte[] encryptedData, string password)
    {
        var plainBytes = Decrypt(encryptedData, password);
        var json = Encoding.UTF8.GetString(plainBytes);
        return BlocksFromJson(json);
    }

    // Format 2.
    internal static byte[] Encrypt(byte[] plainData, string password, int iterations = Iterations)
    {
        var result = new byte[PrefixSize + HeaderSize + plainData.Length];
        var prefix = result.AsSpan(0, PrefixSize);
        Marker.CopyTo(prefix);
        BinaryPrimitives.WriteInt32LittleEndian(prefix[Marker.Length..], iterations);

        var salt = result.AsSpan(PrefixSize, SaltSize);
        var nonce = result.AsSpan(PrefixSize + SaltSize, NonceSize);
        var tag = result.AsSpan(PrefixSize + SaltSize + NonceSize, TagSize);
        var cipherText = result.AsSpan(PrefixSize + HeaderSize);
        RandomNumberGenerator.Fill(salt);
        RandomNumberGenerator.Fill(nonce);

        using var aes = new AesGcm(DeriveKey(password, salt, iterations), TagSize);
        aes.Encrypt(nonce, plainData, cipherText, tag, associatedData: prefix);
        return result;
    }

    // The format the payload was written in: 2 for this release's, 1 for older ones.
    public static int FormatOf(byte[] packed) => HasFormat2Prefix(packed, out _) ? 2 : 1;

    internal static byte[] Decrypt(byte[] packed, string password)
    {
        if (HasFormat2Prefix(packed, out var iterations))
        {
            try
            {
                return DecryptCore(packed.AsSpan(PrefixSize), password, iterations, packed.AsSpan(0, PrefixSize));
            }
            catch (CryptographicException)
            {
                // A wrong password — or a format-1 payload whose random salt happens to begin
                // with the marker (one in four billion): it is tried as such below.
            }
        }

        if (packed.Length < HeaderSize)
            throw new CryptographicException("Invalid encrypted data.");

        return DecryptCore(packed, password, LegacyIterations, ReadOnlySpan<byte>.Empty);
    }

    private static bool HasFormat2Prefix(byte[] packed, out int iterations)
    {
        iterations = 0;
        if (packed.Length < PrefixSize + HeaderSize || !packed.AsSpan(0, Marker.Length).SequenceEqual(Marker))
            return false;

        iterations = BinaryPrimitives.ReadInt32LittleEndian(packed.AsSpan(Marker.Length, sizeof(int)));
        return iterations is > 0 and <= MaxIterations;
    }

    // [salt][nonce][tag][ciphertext]
    private static byte[] DecryptCore(ReadOnlySpan<byte> body, string password, int iterations, ReadOnlySpan<byte> associatedData)
    {
        var salt = body[..SaltSize];
        var nonce = body.Slice(SaltSize, NonceSize);
        var tag = body.Slice(SaltSize + NonceSize, TagSize);
        var cipherText = body[HeaderSize..];
        var plainData = new byte[cipherText.Length];

        using var aes = new AesGcm(DeriveKey(password, salt, iterations), TagSize);
        aes.Decrypt(nonce, cipherText, tag, plainData, associatedData);
        return plainData;
    }

    private static byte[] DeriveKey(string password, ReadOnlySpan<byte> salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, KeySize);

    // The plain JSON inside the encrypted payload; also what a plain note's versions hold.
    public static string BlocksToJson(IReadOnlyList<NoteBlock> blocks)
    {
        var dtos = blocks.Select(b => b.Match(
            text: t => new BlockDto
            {
                Type = "text", Id = b.Id, SortOrder = b.SortOrder,
                RichText = t.RichText, PlainText = t.PlainText
            },
            file: f => new BlockDto
            {
                Type = "file", Id = b.Id, SortOrder = b.SortOrder,
                FileData = Convert.ToBase64String(f.Data),
                FileName = f.FileName, FileExtension = f.Extension, FileSizeBytes = f.SizeBytes
            },
            link: l => new BlockDto
            {
                Type = "link", Id = b.Id, SortOrder = b.SortOrder,
                LinkUrl = l.Url.Value.ToString(), LinkDescription = l.Description
            },
            // Same string the NoteBlocks.ChecklistJson column holds, so there is one
            // item format whether the note is encrypted or not.
            checklist: c => new BlockDto
            {
                Type = "checklist", Id = b.Id, SortOrder = b.SortOrder,
                ChecklistJson = ChecklistJson.Serialize(c.Items)
            },
            // Same string as the NoteBlocks.SecretJson column, as for checklists.
            secret: s => new BlockDto
            {
                Type = "secret", Id = b.Id, SortOrder = b.SortOrder,
                SecretJson = SecretJson.Serialize(s)
            },
            code: c => new BlockDto
            {
                Type = "code", Id = b.Id, SortOrder = b.SortOrder,
                PlainText = c.Content
            }
        )).ToList();

        return JsonSerializer.Serialize(dtos);
    }

    public static IReadOnlyList<NoteBlock> BlocksFromJson(string json)
    {
        var dtos = JsonSerializer.Deserialize<List<BlockDto>>(json) ?? [];
        var blocks = new List<NoteBlock>();

        foreach (var dto in dtos.OrderBy(d => d.SortOrder))
        {
            NoteBlock block = dto.Type switch
            {
                "text" => new NoteBlock.Text(dto.RichText ?? string.Empty, dto.PlainText ?? string.Empty)
                    { Id = dto.Id, SortOrder = dto.SortOrder },
                "file" => new NoteBlock.File(
                    Convert.FromBase64String(dto.FileData ?? string.Empty),
                    dto.FileName ?? "unknown",
                    dto.FileExtension ?? "",
                    dto.FileSizeBytes ?? 0)
                    { Id = dto.Id, SortOrder = dto.SortOrder },
                "link" => CreateLinkBlock(dto),
                "checklist" => new NoteBlock.Checklist(ChecklistJson.Deserialize(dto.ChecklistJson))
                    { Id = dto.Id, SortOrder = dto.SortOrder },
                "secret" => SecretJson.Deserialize(dto.SecretJson) with { Id = dto.Id, SortOrder = dto.SortOrder },
                "code" => new NoteBlock.Code(dto.PlainText ?? string.Empty) { Id = dto.Id, SortOrder = dto.SortOrder },
                _ => throw new InvalidOperationException($"Unknown block type: {dto.Type}")
            };
            blocks.Add(block);
        }

        return blocks;
    }

    private static NoteBlock CreateLinkBlock(BlockDto dto)
    {
        var urlResult = LinkUrl.From(dto.LinkUrl);
        var url = urlResult.Match(
            success: u => u,
            failure: _ => LinkUrl.From("https://invalid").Match(u => u,
                _ => throw new InvalidOperationException()));
        return new NoteBlock.Link(url, dto.LinkDescription ?? string.Empty)
            { Id = dto.Id, SortOrder = dto.SortOrder };
    }

    private sealed class BlockDto
    {
        public string Type { get; init; } = string.Empty;
        public Guid Id { get; init; }
        public int SortOrder { get; init; }
        public string? RichText { get; init; }
        public string? PlainText { get; init; }
        public string? FileData { get; init; }
        public string? FileName { get; init; }
        public string? FileExtension { get; init; }
        public long? FileSizeBytes { get; init; }
        public string? LinkUrl { get; init; }
        public string? LinkDescription { get; init; }
        public string? ChecklistJson { get; init; }
        public string? SecretJson { get; init; }
    }
}
