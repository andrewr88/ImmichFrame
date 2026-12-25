using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using ImmichFrame.Core.Helpers;
using ThumbHashes;

namespace ImmichFrame.Core.Models;

/// <summary>
/// An Immich asset as ImmichFrame serves it to its clients. Only carries the fields ImmichFrame uses,
/// so the client contract does not change with every Immich API release.
/// </summary>
/// <remarks>
/// [Required] marks the fields ImmichFrame always fills, so the generated frontend types
/// (openApi/swagger.json, immichFrameApi.ts) declare them non-optional and non-null. A text can still
/// be empty, as the name of most people is, and would be declared not to be without AllowEmptyStrings.
/// </remarks>
public class AssetResponseDto
{
    public required Guid Id { get; set; }

    [Required]
    public AssetTypeEnum Type { get; set; }

    [Required(AllowEmptyStrings = true)]
    public string OriginalFileName { get; set; } = string.Empty;

    [Required]
    public DateTimeOffset LocalDateTime { get; set; }

    [Required]
    public bool IsArchived { get; set; }

    /// <summary>Video duration in milliseconds, null for images.</summary>
    public int? Duration { get; set; }

    /// <summary>Base64 thumbhash of the asset.</summary>
    public string? Thumbhash { get; set; }

    public ExifResponseDto? ExifInfo { get; set; }

    public List<PersonResponseDto>? People { get; set; }

    public List<TagResponseDto>? Tags { get; set; }

    /// <summary>The Immich server the asset belongs to. Set by ImmichFrame, not by Immich.</summary>
    public string? ImmichServerUrl { get; set; }

    [JsonIgnore]
    public Stream? ThumbhashImage => GetThumbHashStream();

    private Stream? GetThumbHashStream()
    {
        if (Thumbhash == null)
            return null;

        // A thumbhash that cannot be decoded costs the asset its placeholder, which a frame shows
        // the image without, rather than costing the frame the image. Each failure is one the
        // input causes: base64 that is not base64 (FormatException); fewer than the five bytes
        // ThumbHash 2.1.1 checks for (ArgumentOutOfRangeException); or five and more, but fewer
        // than the hash's own header says it has - which ThumbHash does not check, and reads past
        // the end of (IndexOutOfRangeException).
        try
        {
            var hash = Convert.FromBase64String(Thumbhash);
            var thumbhash = new ThumbHash(hash);
            return ImageHelper.SaveDataUrlToStream(thumbhash.ToDataUrl());
        }
        catch (Exception e) when (e is FormatException or ArgumentException or IndexOutOfRangeException)
        {
            return null;
        }
    }
}

public enum AssetTypeEnum
{
    Image,
    Video,
    Audio,
    Other
}

public class ExifResponseDto
{
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public DateTimeOffset? DateTimeOriginal { get; set; }
    public string? Description { get; set; }
    public long? ExifImageWidth { get; set; }
    public long? ExifImageHeight { get; set; }
    public string? Orientation { get; set; }
    public long? FileSizeInByte { get; set; }
    public string? Make { get; set; }
    public string? Model { get; set; }
    public double? FNumber { get; set; }
    public string? ExposureTime { get; set; }
    public double? FocalLength { get; set; }
    public long? Iso { get; set; }
    public int? Rating { get; set; }
}

public class PersonResponseDto
{
    public required Guid Id { get; set; }

    [Required(AllowEmptyStrings = true)]
    public string Name { get; set; } = string.Empty;

    public DateOnly? BirthDate { get; set; }
}

public class TagResponseDto
{
    public required Guid Id { get; set; }

    [Required(AllowEmptyStrings = true)]
    public string Name { get; set; } = string.Empty;

    /// <summary>The full tag path, e.g. "Parent/Child".</summary>
    [Required(AllowEmptyStrings = true)]
    public string Value { get; set; } = string.Empty;
}

public class AssetFaceResponseDto
{
    public required Guid Id { get; set; }

    [Required]
    public long BoundingBoxX1 { get; set; }

    [Required]
    public long BoundingBoxX2 { get; set; }

    [Required]
    public long BoundingBoxY1 { get; set; }

    [Required]
    public long BoundingBoxY2 { get; set; }

    [Required]
    public long ImageWidth { get; set; }

    [Required]
    public long ImageHeight { get; set; }

    public PersonResponseDto? Person { get; set; }
}

public class AlbumResponseDto
{
    public required Guid Id { get; set; }

    [Required(AllowEmptyStrings = true)]
    public string AlbumName { get; set; } = string.Empty;

    [Required]
    public long AssetCount { get; set; }
}
