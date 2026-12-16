using System.Security.Cryptography;

using Vestigo.RegistryProbe;

namespace Vestigo.ConfigSnapshots;

public sealed partial class ConfigSnapshotManager
{
    private const string RegistryKind = "registry";

    private async Task<OperationResult<List<CapturedRegistry>>> PlanRegistryAsync(
        IReadOnlyList<RegistrySnapshotTarget> targets,
        long usedBytes,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        if (targets.Count == 0)
        {
            return OperationResult<List<CapturedRegistry>>.Ok([]);
        }

        if (_registryStore is null)
        {
            return Fail<List<CapturedRegistry>>("registry_module_disabled", "The Registry module is not enabled.");
        }

        List<CapturedRegistry> planned = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        long total = usedBytes;
        int index = 0;
        foreach (RegistrySnapshotTarget target in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (target is null || string.IsNullOrWhiteSpace(target.Path))
            {
                return Fail<List<CapturedRegistry>>("invalid_path", "Registry path is required.");
            }

            if (target.ValueName is null)
            {
                return Fail<List<CapturedRegistry>>(
                    "invalid_request",
                    "Registry value name is required. Use an empty string for the default value.");
            }

            if (target.ValueName.Contains('\0') || target.ValueName.Length > 16383)
            {
                return Fail<List<CapturedRegistry>>("invalid_request", "Registry value name is not supported.");
            }

            if (!TrySnapshotView(target.View, out RegistryViewKind view, out string canonicalView))
            {
                return Fail<List<CapturedRegistry>>("invalid_request", "Registry view must be 32 or 64.");
            }

            OperationResult<RegistryPathDecision> decision = RegistryPathPolicy.CheckWrite(
                target.Path,
                _options.Registry,
                ConsoleLookup());
            if (!decision.Success || decision.Value is null)
            {
                return decision.FailAs<List<CapturedRegistry>>();
            }

            string identity = decision.Value.Canonical + "\0" + target.ValueName + "\0" + canonicalView;
            if (!seen.Add(identity))
            {
                return Fail<List<CapturedRegistry>>("duplicate_path", "Duplicate registry value in the snapshot.");
            }

            index++;
            OperationResult<LiveRegistryValue> live = ReadRegistry(view, decision.Value, target.ValueName);
            if (!live.Success || live.Value is null)
            {
                return live.FailAs<List<CapturedRegistry>>();
            }

            LiveRegistryValue value = live.Value;
            if (!value.Exists)
            {
                planned.Add(new CapturedRegistry(
                    new SnapshotRegistryEntry(
                        target.Path,
                        decision.Value.Canonical,
                        target.ValueName,
                        canonicalView,
                        false,
                        null,
                        null,
                        0,
                        null),
                    null));
                continue;
            }

            if (!IsRestorableType(value.Type))
            {
                return Fail<List<CapturedRegistry>>("invalid_request", "Registry value type cannot be restored.");
            }

            byte[] data = value.Data ?? [];
            if (total > maxBytes - data.Length)
            {
                return Fail<List<CapturedRegistry>>(
                    "snapshot_too_large",
                    $"Snapshot bytes would exceed the {maxBytes} byte limit.");
            }

            total += data.Length;
            planned.Add(new CapturedRegistry(
                new SnapshotRegistryEntry(
                    target.Path,
                    decision.Value.Canonical,
                    target.ValueName,
                    canonicalView,
                    true,
                    value.Type,
                    null,
                    data.Length,
                    RegistryBlobName(index)),
                data));
        }

        return OperationResult<List<CapturedRegistry>>.Ok(planned);
    }

    private async Task<OperationResult<List<SnapshotRegistryEntry>>> CopyRegistryAsync(
        string staging,
        IReadOnlyList<CapturedRegistry> planned,
        long room,
        CancellationToken cancellationToken)
    {
        List<SnapshotRegistryEntry> copied = [];
        long total = 0;
        foreach (CapturedRegistry item in planned)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!item.Entry.Existed || item.Data is null)
            {
                copied.Add(item.Entry);
                continue;
            }

            if (string.IsNullOrEmpty(item.Entry.BlobName) || !IsSafeBlobName(item.Entry.BlobName))
            {
                return Fail<List<SnapshotRegistryEntry>>("invalid_manifest", "Snapshot entry is missing its stored bytes.");
            }

            if (total > room - item.Data.Length)
            {
                return Fail<List<SnapshotRegistryEntry>>("snapshot_too_large", "Snapshot bytes would exceed the configured limit.");
            }

            string blob = Path.Combine(staging, item.Entry.BlobName);
            try
            {
                await File.WriteAllBytesAsync(blob, item.Data, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Fail<List<SnapshotRegistryEntry>>("io_error", "The snapshot could not be stored.");
            }

            total += item.Data.Length;
            copied.Add(item.Entry with
            {
                Sha256 = Convert.ToHexString(SHA256.HashData(item.Data)),
                ByteLength = item.Data.Length
            });
        }

        return OperationResult<List<SnapshotRegistryEntry>>.Ok(copied);
    }

    private async Task<OperationResult<List<ConfigSnapshotRegistryDiff>>> DiffRegistryAsync(
        ConfigSnapshotManifest manifest,
        CancellationToken cancellationToken)
    {
        if (manifest.RegistryEntries.Count == 0)
        {
            return OperationResult<List<ConfigSnapshotRegistryDiff>>.Ok([]);
        }

        if (_registryStore is null)
        {
            return Fail<List<ConfigSnapshotRegistryDiff>>("registry_module_disabled", "The Registry module is not enabled.");
        }

        List<ConfigSnapshotRegistryDiff> diffs = [];
        foreach (SnapshotRegistryEntry entry in manifest.RegistryEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            OperationResult<RegistryPathDecision> decision = ResolveRegistryForRead(entry);
            if (!decision.Success || decision.Value is null)
            {
                return decision.FailAs<List<ConfigSnapshotRegistryDiff>>();
            }

            if (!TrySnapshotView(entry.View, out RegistryViewKind view, out _))
            {
                return Fail<List<ConfigSnapshotRegistryDiff>>("invalid_manifest", "Snapshot registry view is not supported.");
            }

            OperationResult<LiveRegistryValue> live = ReadRegistry(view, decision.Value, entry.ValueName);
            if (!live.Success || live.Value is null)
            {
                return live.FailAs<List<ConfigSnapshotRegistryDiff>>();
            }

            diffs.Add(DescribeRegistryDiff(entry, live.Value));
        }

        return OperationResult<List<ConfigSnapshotRegistryDiff>>.Ok(diffs);
    }

    private OperationResult<ConfigSnapshotRestoreResult> ValidateRegistryRestore(IReadOnlyList<SnapshotRegistryEntry> entries)
    {
        if (_registryStore is null || _registryWriter is null)
        {
            return Fail<ConfigSnapshotRestoreResult>("registry_module_disabled", "The Registry module is not enabled.");
        }

        foreach (SnapshotRegistryEntry entry in entries)
        {
            OperationResult<RegistryPathDecision> decision = RegistryPathPolicy.CheckWrite(
                entry.RequestedPath,
                _options.Registry,
                ConsoleLookup());
            if (!decision.Success || decision.Value is null)
            {
                return decision.FailAs<ConfigSnapshotRestoreResult>();
            }

            if (!decision.Value.Canonical.Equals(entry.CanonicalPath, StringComparison.OrdinalIgnoreCase))
            {
                return Fail<ConfigSnapshotRestoreResult>(
                    "invalid_path",
                    $"'{entry.RequestedPath}' no longer resolves to the captured registry key.");
            }

            if (!TrySnapshotView(entry.View, out _, out _))
            {
                return Fail<ConfigSnapshotRestoreResult>("invalid_manifest", "Snapshot registry view is not supported.");
            }

            if (!entry.Existed)
            {
                continue;
            }

            if (entry.ValueType is null || !IsRestorableType(entry.ValueType)
                || string.IsNullOrEmpty(entry.Sha256)
                || string.IsNullOrEmpty(entry.BlobName)
                || !IsSafeBlobName(entry.BlobName)
                || entry.ByteLength < 0
                || entry.ByteLength > _options.ConfigSnapshots.MaxSnapshotBytes)
            {
                return Fail<ConfigSnapshotRestoreResult>("invalid_manifest", "Snapshot registry entry cannot be restored.");
            }
        }

        return OperationResult<ConfigSnapshotRestoreResult>.Ok(new ConfigSnapshotRestoreResult("", []));
    }

    private async Task<ConfigSnapshotRestoreItem> RestoreRegistryOneAsync(
        string snapshotDirectory,
        SnapshotRegistryEntry entry,
        IReadOnlyDictionary<string, string>? expectedCurrentHashes,
        bool force,
        bool verify,
        CancellationToken cancellationToken)
    {
        OperationResult<RegistryPathDecision> decision = RegistryPathPolicy.CheckWrite(
            entry.RequestedPath,
            _options.Registry,
            ConsoleLookup());
        if (!decision.Success || decision.Value is null)
        {
            return RegistryItem(entry, "failed", false, null, decision.Error, []);
        }

        if (!TrySnapshotView(entry.View, out RegistryViewKind view, out _))
        {
            return RegistryItem(entry, "failed", false, null, "Snapshot registry view is not supported.", []);
        }

        OperationResult<LiveRegistryValue> liveResult = ReadRegistry(view, decision.Value, entry.ValueName);
        if (!liveResult.Success || liveResult.Value is null)
        {
            return RegistryItem(entry, "failed", false, null, liveResult.Error, []);
        }

        LiveRegistryValue live = liveResult.Value;
        if (expectedCurrentHashes is not null)
        {
            string? expected = LookupExpectedRegistry(expectedCurrentHashes, entry);
            if (expected is null && !force)
            {
                return RegistryItem(entry, "conflict", false, live.Sha256, "Not listed in expectedCurrentHashes.", []);
            }

            if (expected is not null && !force && !TokenEquals(expected, LiveRegistryToken(live)))
            {
                return RegistryItem(entry, "conflict", false, live.Sha256, "Current content does not match expectedCurrentHashes.", []);
            }
        }

        bool contentMatches = live.Exists && entry.Existed
            && string.Equals(entry.ValueType, live.Type, StringComparison.OrdinalIgnoreCase)
            && string.Equals(entry.Sha256, live.Sha256, StringComparison.OrdinalIgnoreCase);
        if (!entry.Existed && !live.Exists)
        {
            return await FinishRegistryAsync(entry, view, decision.Value, "unchanged", null, verify, cancellationToken)
                .ConfigureAwait(false);
        }

        if (contentMatches)
        {
            return await FinishRegistryAsync(entry, view, decision.Value, "unchanged", live.Sha256, verify, cancellationToken)
                .ConfigureAwait(false);
        }

        if (_registryWriter is null)
        {
            return RegistryItem(entry, "failed", false, null, "The Registry module is not enabled.", []);
        }

        OperationResult<bool> written;
        if (!entry.Existed)
        {
            written = _registryWriter.DeleteValue(view, decision.Value.Hive, decision.Value.SubKey, entry.ValueName);
            if (!written.Success)
            {
                return RegistryItem(entry, "failed", false, null, written.Error, []);
            }

            return await FinishRegistryAsync(entry, view, decision.Value, "deleted", null, verify, cancellationToken)
                .ConfigureAwait(false);
        }

        OperationResult<byte[]> payload = await ReadRegistryBlobAsync(snapshotDirectory, entry, cancellationToken)
            .ConfigureAwait(false);
        if (!payload.Success || payload.Value is null)
        {
            return RegistryItem(entry, "failed", false, null, payload.Error, []);
        }

        written = _registryWriter.SetValue(
            view,
            decision.Value.Hive,
            decision.Value.SubKey,
            entry.ValueName,
            entry.ValueType!,
            payload.Value);
        if (!written.Success)
        {
            return RegistryItem(entry, "failed", false, null, written.Error, []);
        }

        return await FinishRegistryAsync(entry, view, decision.Value, "restored", entry.Sha256, verify, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<ConfigSnapshotRestoreItem> FinishRegistryAsync(
        SnapshotRegistryEntry entry,
        RegistryViewKind view,
        RegistryPathDecision decision,
        string status,
        string? sha256,
        bool verify,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!verify)
        {
            return RegistryItem(entry, status, false, sha256, null, []);
        }

        OperationResult<LiveRegistryValue> liveResult = ReadRegistry(view, decision, entry.ValueName);
        if (!liveResult.Success || liveResult.Value is null)
        {
            return RegistryItem(entry, status, false, sha256, liveResult.Error, ["io"]);
        }

        List<string> differences = [];
        LiveRegistryValue live = liveResult.Value;
        if (entry.Existed)
        {
            if (!live.Exists)
            {
                differences.Add("existence");
            }
            else
            {
                if (!string.Equals(entry.ValueType, live.Type, StringComparison.OrdinalIgnoreCase))
                {
                    differences.Add("valueType");
                }

                if (!string.Equals(entry.Sha256, live.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    differences.Add("sha256");
                }
            }
        }
        else if (live.Exists)
        {
            differences.Add("existence");
        }

        return RegistryItem(entry, status, differences.Count == 0, live.Sha256 ?? sha256, null, differences);
    }

    private OperationResult<RegistryPathDecision> ResolveRegistryForRead(SnapshotRegistryEntry entry)
    {
        string? consoleSid = SidFor(entry.RequestedPath);
        if (RegistryPathPolicy.NeedsConsoleUser(entry.RequestedPath) && string.IsNullOrWhiteSpace(consoleSid))
        {
            ConsoleUserLookup lookup = _registryStore!.LookupConsoleUser();
            return OperationResult<RegistryPathDecision>.Fail(
                lookup.ErrorCode ?? "no_interactive_session",
                lookup.Error ?? "No user is logged on at the console.",
                lookup.Reason);
        }

        OperationResult<RegistryPathDecision> canonical = RegistryPathPolicy.Canonicalize(entry.RequestedPath, consoleSid);
        if (!canonical.Success || canonical.Value is null)
        {
            return canonical;
        }

        if (!canonical.Value.Canonical.Equals(entry.CanonicalPath, StringComparison.OrdinalIgnoreCase))
        {
            return Fail<RegistryPathDecision>(
                "invalid_path",
                $"'{entry.RequestedPath}' no longer resolves to the captured registry key.");
        }

        if (RegistryPathPolicy.IsDeniedForWrite(canonical.Value.Canonical, consoleSid, _options.Registry))
        {
            return Fail<RegistryPathDecision>("denied_path", "Registry path is denied.");
        }

        return canonical;
    }

    private OperationResult<LiveRegistryValue> ReadRegistry(
        RegistryViewKind view,
        RegistryPathDecision decision,
        string valueName)
    {
        if (_registryStore is null)
        {
            return Fail<LiveRegistryValue>("registry_module_disabled", "The Registry module is not enabled.");
        }

        RegistryOpen opened = _registryStore.Open(view, decision.Hive, decision.SubKey, RefuseRegistryLinks);
        if (opened.Key is null)
        {
            if (opened.ErrorCode == "key_not_found")
            {
                return OperationResult<LiveRegistryValue>.Ok(LiveRegistryValue.Absent());
            }

            return Fail<LiveRegistryValue>(opened.ErrorCode ?? "io_error", opened.Error ?? "The registry value could not be read.");
        }

        using IRegistryKey key = opened.Key;
        int stringCap = checked((_options.Registry.MaxValueStringLength + 1) * 2);
        RegistryRawValue raw = key.Read(valueName, _options.Registry.MaxBinaryBytes, stringCap);
        if (!raw.Found)
        {
            if (raw.ErrorCode == "value_not_found")
            {
                return OperationResult<LiveRegistryValue>.Ok(LiveRegistryValue.Absent());
            }

            return Fail<LiveRegistryValue>(raw.ErrorCode ?? "io_error", raw.Error ?? "The registry value could not be read.");
        }

        if (raw.TooLarge || raw.Data is null)
        {
            return Fail<LiveRegistryValue>(
                "value_too_large",
                $"Registry value is {raw.ByteLength} bytes, above the configured limit.");
        }

        if (raw.Type.Equals("REG_LINK", StringComparison.OrdinalIgnoreCase))
        {
            return Fail<LiveRegistryValue>("symlink_refused", "Registry symbolic links are refused for snapshot restore.");
        }

        byte[] copy = raw.Data.ToArray();
        return OperationResult<LiveRegistryValue>.Ok(new LiveRegistryValue(
            true,
            raw.Type,
            Convert.ToHexString(SHA256.HashData(copy)),
            copy));
    }

    private async Task<OperationResult<byte[]>> ReadRegistryBlobAsync(
        string snapshotDirectory,
        SnapshotRegistryEntry entry,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(entry.BlobName) || !IsSafeBlobName(entry.BlobName) || entry.ByteLength < 0)
        {
            return Fail<byte[]>("invalid_manifest", "Snapshot entry is missing its stored bytes.");
        }

        string blob = Path.Combine(snapshotDirectory, entry.BlobName);
        if (!IsContained(blob))
        {
            return Fail<byte[]>("invalid_manifest", "Snapshot blob escapes the snapshot directory.");
        }

        try
        {
            FileInfo info = new(blob);
            if (!info.Exists || info.Length != entry.ByteLength)
            {
                return Fail<byte[]>("invalid_manifest", "Snapshot entry is missing its stored bytes.");
            }

            byte[] data = new byte[entry.ByteLength];
            if (data.Length > 0)
            {
                await using FileStream stream = OpenRead(blob);
                await stream.ReadExactlyAsync(data, cancellationToken).ConfigureAwait(false);
            }

            string hash = Convert.ToHexString(SHA256.HashData(data));
            if (!hash.Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return Fail<byte[]>("invalid_manifest", "Snapshot entry does not match its stored bytes.");
            }

            return OperationResult<byte[]>.Ok(data);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail<byte[]>("io_error", "The snapshot could not be read.");
        }
    }

    private static ConfigSnapshotRegistryDiff DescribeRegistryDiff(SnapshotRegistryEntry entry, LiveRegistryValue live)
    {
        string status;
        if (entry.Existed && !live.Exists)
        {
            status = "deleted";
        }
        else if (!entry.Existed && live.Exists)
        {
            status = "created";
        }
        else if (!entry.Existed)
        {
            status = "unchanged";
        }
        else if (!string.Equals(entry.ValueType, live.Type, StringComparison.OrdinalIgnoreCase))
        {
            status = "type_changed";
        }
        else if (!string.Equals(entry.Sha256, live.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            status = "modified";
        }
        else
        {
            status = "unchanged";
        }

        return new ConfigSnapshotRegistryDiff(
            entry.RequestedPath,
            entry.CanonicalPath,
            entry.ValueName,
            entry.View,
            status,
            entry.Existed,
            live.Exists,
            entry.ValueType,
            live.Type,
            entry.Sha256,
            live.Sha256);
    }

    private Func<ConsoleUserLookup>? ConsoleLookup() =>
        _registryStore is null ? null : _registryStore.LookupConsoleUser;

    private string? SidFor(string? path)
    {
        if (!RegistryPathPolicy.NeedsConsoleUser(path) || _registryStore is null)
        {
            return null;
        }

        return _registryStore.LookupConsoleUser().Sid;
    }

    private static OperationResult<RegistryPathDecision> RefuseRegistryLinks(string logicalPath, string targetPath) =>
        OperationResult<RegistryPathDecision>.Fail(
            "symlink_refused",
            "Registry symbolic links are refused for snapshot restore.");

    private static bool TrySnapshotView(string? view, out RegistryViewKind kind, out string canonical)
    {
        switch (view?.Trim().ToLowerInvariant())
        {
            case "64":
            case "registry64":
                kind = RegistryViewKind.Registry64;
                canonical = "64";
                return true;
            case "32":
            case "registry32":
                kind = RegistryViewKind.Registry32;
                canonical = "32";
                return true;
            default:
                kind = default;
                canonical = "";
                return false;
        }
    }

    private static bool IsRestorableType(string? type) => type?.Trim().ToUpperInvariant() switch
    {
        "REG_SZ" or "REG_EXPAND_SZ" or "REG_MULTI_SZ" or "REG_DWORD" or "REG_QWORD" or "REG_BINARY" or "REG_NONE" => true,
        _ => false
    };

    private static string? LookupExpectedRegistry(IReadOnlyDictionary<string, string> expected, SnapshotRegistryEntry entry)
    {
        string requested = entry.RequestedPath + "\\" + entry.ValueName;
        string canonical = entry.CanonicalPath + "\\" + entry.ValueName;
        string requestedView = requested + "\\" + entry.View;
        string canonicalView = canonical + "\\" + entry.View;
        string? byCanonical = null;
        string? byView = null;
        foreach ((string key, string value) in expected)
        {
            if (string.Equals(key, requestedView, StringComparison.OrdinalIgnoreCase))
            {
                return value;
            }

            if (byView is null && string.Equals(key, canonicalView, StringComparison.OrdinalIgnoreCase))
            {
                byView = value;
            }

            if (string.Equals(key, requested, StringComparison.OrdinalIgnoreCase))
            {
                byCanonical ??= value;
                if (byView is null)
                {
                    byView = value;
                }
            }

            if (byCanonical is null && string.Equals(key, canonical, StringComparison.OrdinalIgnoreCase))
            {
                byCanonical = value;
            }
        }

        return byView ?? byCanonical;
    }

    private static string LiveRegistryToken(LiveRegistryValue live) =>
        live.Exists && live.Sha256 is not null ? live.Sha256 : AbsentToken;

    private static string RegistryBlobName(int index) => $"r{index:0000}.blob";

    private static ConfigSnapshotRestoreItem RegistryItem(
        SnapshotRegistryEntry entry,
        string status,
        bool verified,
        string? sha256,
        string? error,
        IReadOnlyList<string> differences) =>
        new(RegistryKind, entry.RequestedPath, entry.CanonicalPath, status, verified, false, sha256, error, differences, entry.ValueName);

    private sealed record CapturedRegistry(SnapshotRegistryEntry Entry, byte[]? Data);

    private sealed record LiveRegistryValue(bool Exists, string? Type, string? Sha256, byte[]? Data)
    {
        public static LiveRegistryValue Absent() => new(false, null, null, null);
    }
}
