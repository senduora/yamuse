using System.ComponentModel;
using Microsoft.Win32.SafeHandles;

namespace YMusic.Native;

internal sealed partial class OfflineLibrary
{
    // A scheduling hint for a completed automatic batch in this session only.
    // Never authorizes a download, playback, deletion or integrity check. Those
    // paths still verify the actual bytes under the protected file handle.
    internal sealed class AutoFavoritesFiles
    {
        private readonly Dictionary<string, FileSecurityPreservation.FileRevision> _files = new(StringComparer.Ordinal);
        private string? _index, _playlists;
        private bool _invalid;
        internal int VerifiedTracks { get; private set; }

        // Both observations run under the library write lock. Capture only
        // stable identities from a successful full hash, never from a forecast.
        internal void ObserveFile(string path, FileSecurityPreservation.FileRevision? before, SafeFileHandle handle)
        {
            if (before is not { } revision || revision != LocalAudioSource.TryReadRevision(handle))
                _invalid = true;
            else if (!_files.TryAdd(path, revision) && _files[path] != revision)
                _invalid = true;
        }

        internal void ObserveBatch(OfflineLibrary library, string? index, DownloadCacheResult[] results)
        {
            if (_invalid || index is null || results.Any(result => result.Item is null)) { _invalid = true; return; }
            if (_index is null)
            {
                _index = index;
                try { _playlists = library.ReadIndexSnapshot(library._playlistIndexPath, stampOnly: true).Stamp.Hash; }
                catch (Exception error) when (IsStorageError(error)) { _invalid = true; }
            }
            if (_index != index || _playlists is null) _invalid = true;
            VerifiedTracks += results.Length;
        }

        internal bool Unchanged(OfflineLibrary library, CancellationToken token)
        {
            if (_invalid || _files.Count == 0 || !library._writeLock.Wait(0, token)) return false;
            try
            {
                library.EnsureRecoveryReadReady();
                using var parents = HoldStorageParents(library._indexPath);
                if (!parents.Complete) return false;
                using var index = OpenIndex(library._indexPath);
                using var playlists = OpenIndex(library._playlistIndexPath);
                if (_index != ReadIndexSnapshot(index, stampOnly: true).Stamp.Hash || _playlists != ReadIndexSnapshot(playlists, stampOnly: true).Stamp.Hash)
                    return false;
                foreach (var (path, revision) in _files)
                {
                    token.ThrowIfCancellationRequested();
                    using var handle = UninstallPathGuard.OpenOwnedFile(path, read: true, deleteAccess: false);
                    if (revision != LocalAudioSource.TryReadRevision(handle)) return false;
                }
                return true;
            }
            catch (Exception error) when (IsStorageError(error)) { return false; }
            finally { library._writeLock.Release(); }
        }

        private static bool IsStorageError(Exception error)
            => error is IOException or UnauthorizedAccessException or MusicException or Win32Exception;
    }
}
