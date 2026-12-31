using System.Runtime.CompilerServices;
using System.Text.Json;

namespace YMusic.Native;

// Shared by the queue and favorites. Neither store accepts media locations
// or credentials in place of descriptive track fields.
internal static class StoredTrackMetadata
{
    // Immutable strings can be reused across captures without retaining rows
    // or the collection after its owner goes away.
    private static readonly ConditionalWeakTable<string, string> CheckedCovers = new();

    internal static string? CheckedCover(string? value)
    {
        if (value is null) return null;
        if (CheckedCovers.TryGetValue(value, out var cached)) return cached;
        if (ArtworkUri.Metadata(value) is not { } normalized) return null;
        if (normalized == value) normalized = value;
        CheckedCovers.TryAdd(value, normalized);
        return normalized;
    }

    // JSON usually creates distinct strings even for adjacent tracks from
    // one album. Reuse a result only for the exact same ordinal input.
    internal struct CoverLookup
    {
        private string? _previous, _metadata;
        internal string? Resolve(string? value)
        {
            if (value is null) return null;
            if (_previous != value)
            {
                _metadata = CheckedCover(value);
                _previous = value;
            }
            else if (_metadata is not null && !ReferenceEquals(_previous, value))
                CheckedCovers.TryAdd(value, _metadata);
            return _metadata;
        }
    }

    internal static bool ValidId(ReadOnlySpan<char> id)
    {
        if (id.Length is 0 or > 512) return false;
        foreach (var c in id)
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')) return false;
        return true;
    }

    internal static bool ValidText(string? value)
    {
        if (value is null || value.Length > 4096) return false;
        foreach (var c in value)
            if (char.IsControl(c)) return false;
        return true;
    }

    // ArtistReference is a sealed immutable record. Copy just the container.
    internal static IReadOnlyList<ArtistReference> CopyArtists(IReadOnlyList<ArtistReference> artists)
    {
        if (artists is null || artists.Count > 100) throw new JsonException();
        var copy = artists.ToArray();
        if (Array.IndexOf(copy, null) >= 0) throw new JsonException();
        return Array.AsReadOnly(copy);
    }

    internal static bool SameArtists(IReadOnlyList<ArtistReference> left, IReadOnlyList<ArtistReference> right)
    {
        if (left.Count != right.Count) return false;
        for (var i = 0; i < left.Count; i++)
            if (left[i] != right[i]) return false;
        return true;
    }
}
