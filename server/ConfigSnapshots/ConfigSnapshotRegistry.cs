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
        IReadOnlyDictionary<SnapshotRegistryEntry, ResolvedExpectedHash>? resolvedExpectedHashes,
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

        if (!decision.Value.Canonical.Equals(entry.CanonicalPath, StringComparison.OrdinalIgnoreCase))
        {
            return RegistryItem(
                entry,
                "failed",
                false,
                null,
                "hkcu_identity_changed: the console user no longer matches the captured registry key.",
                []);
        }

        if (!TrySnapshotView(entry.View, out RegistryViewKind view, out _))
        {
            return RegistryItem(entry, "failed", false, null, "Snapshot registry view is not supported.", []);
        }

        bool hashGuard = resolvedExpectedHashes is not null && !force;
        LiveRegistryValue? live = null;
        if (hashGuard)
        {
            ConfigSnapshotRestoreItem? blocked = GuardRegistryHash(
                entry,
                view,
                decision.Value,
                resolvedExpectedHashes!,
                out live);
            if (blocked is not null)
            {
                return blocked;
            }
        }

        if (live is not null)
        {
            bool contentMatches = live.Exists && entry.Existed
                && string.Equals(entry.ValueType, live.Type, StringComparison.OrdinalIgnoreCase)
                && string.Equals(entry.Sha256, live.Sha256, StringComparison.OrdinalIgnoreCase);
            if ((!entry.Existed && !live.Exists) || contentMatches)
            {
                return await FinishRegistryAsync(
                    entry,
                    view,
                    decision.Value,
                    "unchanged",
                    contentMatches ? live.Sha256 : null,
                    verify,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        if (_registryWriter is null)
        {
            return RegistryItem(entry, "failed", false, null, "The Registry module is not enabled.", []);
        }

        OperationResult<bool> written;
        if (!entry.Existed)
        {
            if (hashGuard)
            {
                // Pre-write check only. RegDeleteValueW has no compare-and-swap parameter.
                ConfigSnapshotRestoreItem? raced = GuardRegistryHash(
                    entry,
                    view,
                    decision.Value,
                    resolvedExpectedHashes!,
                    out _);
                if (raced is not null)
                {
                    return raced;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            written = _registryWriter.DeleteValue(view, decision.Value.Hive, decision.Value.SubKey, entry.ValueName);
            if (!written.Success)
            {
                if (string.Equals(written.ErrorCode, "key_not_found", StringComparison.Ordinal))
                {
                    return await FinishRegistryAsync(entry, view, decision.Value, "unchanged", null, verify, cancellationToken)
                        .ConfigureAwait(false);
                }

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

        if (hashGuard)
        {
            // Pre-write check only. RegSetValueExW has no compare-and-swap parameter.
            ConfigSnapshotRestoreItem? raced = GuardRegistryHash(
                entry,
                view,
                decision.Value,
                resolvedExpectedHashes!,
                out _);
            if (raced is not null)
            {
                return raced;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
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

    /// <summary>
    ///     Reads the live value and returns a conflict when the required hash cannot be checked or does not match.
    ///     Returns null when the guard passes. This is not an atomic compare-and-swap.
    /// </summary>
    private ConfigSnapshotRestoreItem? GuardRegistryHash(
        SnapshotRegistryEntry entry,
        RegistryViewKind view,
        RegistryPathDecision decision,
        IReadOnlyDictionary<SnapshotRegistryEntry, ResolvedExpectedHash> resolvedExpectedHashes,
        out LiveRegistryValue? live)
    {
        live = null;
        OperationResult<LiveRegistryValue> liveResult = ReadRegistry(view, decision, entry.ValueName);
        if (!liveResult.Success || liveResult.Value is null)
        {
            if (!entry.Existed && IsKeyNotFound(liveResult.ErrorCode))
            {
                live = LiveRegistryValue.Absent();
            }
            else
            {
                return RegistryItem(
                    entry,
                    "conflict",
                    false,
                    null,
                    liveResult.Error ?? "Current registry value could not be read.",
                    []);
            }
        }
        else
        {
            live = liveResult.Value;
        }

        if (!resolvedExpectedHashes.TryGetValue(entry, out ResolvedExpectedHash resolved))
        {
            return RegistryItem(entry, "conflict", false, live.Sha256, "Not listed in expectedCurrentHashes.", []);
        }

        if (resolved.Conflicting)
        {
            return RegistryItem(entry, "conflict", false, live.Sha256, "Conflicting expectedCurrentHashes entries for this registry value.", []);
        }

        if (!TokenEquals(resolved.Hash!, LiveRegistryToken(live)))
        {
            return RegistryItem(
                entry,
                "conflict",
                false,
                live.Sha256,
                "Current content does not match expectedCurrentHashes.",
                []);
        }

        return null;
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
            if (!entry.Existed && IsKeyNotFound(liveResult.ErrorCode))
            {
                return RegistryItem(entry, status, true, sha256, null, []);
            }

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
        OperationResult<string?> sid = RegistryPathPolicy.ResolveConsoleSid(
            entry.RequestedPath,
            _options.Registry,
            ConsoleLookup());
        if (!sid.Success)
        {
            return sid.FailAs<RegistryPathDecision>();
        }

        string? consoleSid = sid.Value;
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

    private readonly record struct ResolvedExpectedHash(string? Hash, bool Conflicting);

    private sealed class EntryHashAccumulator
    {
        public string? ViewRequested;
        public bool ViewRequestedConflict;
        public string? ViewCanonical;
        public bool ViewCanonicalConflict;
        public string? PlainRequested;
        public bool PlainRequestedConflict;
        public string? PlainCanonical;
        public bool PlainCanonicalConflict;

        public void Record(HashRank rank, string hash)
        {
            switch (rank)
            {
                case HashRank.ViewRequested:
                    Merge(ref ViewRequested, ref ViewRequestedConflict, hash);
                    break;
                case HashRank.ViewCanonical:
                    Merge(ref ViewCanonical, ref ViewCanonicalConflict, hash);
                    break;
                case HashRank.PlainRequested:
                    Merge(ref PlainRequested, ref PlainRequestedConflict, hash);
                    break;
                case HashRank.PlainCanonical:
                    Merge(ref PlainCanonical, ref PlainCanonicalConflict, hash);
                    break;
            }
        }

        public bool TryFinalize(out ResolvedExpectedHash result)
        {
            if (ViewRequested is not null || ViewRequestedConflict)
            {
                result = new ResolvedExpectedHash(ViewRequested, ViewRequestedConflict);
                return true;
            }

            if (ViewCanonical is not null || ViewCanonicalConflict)
            {
                result = new ResolvedExpectedHash(ViewCanonical, ViewCanonicalConflict);
                return true;
            }

            if (PlainRequested is not null || PlainRequestedConflict)
            {
                result = new ResolvedExpectedHash(PlainRequested, PlainRequestedConflict);
                return true;
            }

            if (PlainCanonical is not null || PlainCanonicalConflict)
            {
                result = new ResolvedExpectedHash(PlainCanonical, PlainCanonicalConflict);
                return true;
            }

            result = default;
            return false;
        }

        private static void Merge(ref string? slot, ref bool conflict, string value)
        {
            string normalized = value.Trim();
            if (slot is null)
            {
                slot = normalized;
            }
            else if (!TokenEquals(slot, normalized))
            {
                conflict = true;
            }
        }
    }

    /// <summary>
    ///     Resolves every <paramref name="expected"/> key once per restore so selector parsing is never repeated
    ///     per entry or on pre-write re-checks, ambiguous explicit/legacy keys are excluded, and conflicting
    ///     hashes at the same winning rank fail deterministically regardless of dictionary iteration order.
    /// </summary>
    private static Dictionary<SnapshotRegistryEntry, ResolvedExpectedHash> ResolveExpectedRegistryHashes(
        IReadOnlyDictionary<string, string> expected,
        IReadOnlyList<SnapshotRegistryEntry> entries)
    {
        Dictionary<SnapshotRegistryEntry, EntryHashAccumulator> accumulators = [];
        foreach ((string key, string value) in expected)
        {
            if (key.Length > MaxSelectorLength)
            {
                continue;
            }

            if (TryParseStructuredRegistrySelector(key, out string structuredKey, out string structuredValue, out string? structuredView))
            {
                ReadOnlySpan<char> keySpan = structuredKey.AsSpan();
                ReadOnlySpan<char> valueSpan = structuredValue.AsSpan();
                foreach (SnapshotRegistryEntry entry in entries)
                {
                    HashRank rank = RankParsedSelector(entry, keySpan, valueSpan, structuredView);
                    if (rank != HashRank.None)
                    {
                        GetOrAddAccumulator(accumulators, entry).Record(rank, value);
                    }
                }

                continue;
            }

            bool explicitAmbiguous = false;
            bool hasExplicit = TryParseExplicitRegistrySelector(key, out ParsedExplicitSelector explicitSelector);
            List<SnapshotRegistryEntry> explicitMatches = hasExplicit
                ? MatchExplicitRegistrySelector(explicitSelector, entries, out explicitAmbiguous)
                : [];

            List<SnapshotRegistryEntry> rawLegacyMatches = [];
            List<(SnapshotRegistryEntry Entry, HashRank Rank)> legacyMatches = [];
            foreach (SnapshotRegistryEntry entry in entries)
            {
                HashRank rank = RankLegacyExpectedKey(key, entry, entries);
                if (rank != HashRank.None)
                {
                    legacyMatches.Add((entry, rank));
                    rawLegacyMatches.Add(entry);
                }
                else if (RegistryPathMatches(entry, key))
                {
                    rawLegacyMatches.Add(entry);
                }
            }

            if (explicitMatches.Count > 0)
            {
                if (explicitAmbiguous)
                {
                    continue;
                }

                if (rawLegacyMatches.Count > 0
                    && HasMultipleRegistryIdentities(explicitMatches, rawLegacyMatches))
                {
                    continue;
                }

                ReadOnlySpan<char> body = explicitSelector.Text.AsSpan(explicitSelector.StartOffset, explicitSelector.Length);
                foreach (SnapshotRegistryEntry entry in explicitMatches)
                {
                    foreach (int split in explicitSelector.Splits)
                    {
                        HashRank rank = RankParsedSelector(entry, body[..split], body[(split + 2)..], explicitSelector.View);
                        if (rank != HashRank.None)
                        {
                            GetOrAddAccumulator(accumulators, entry).Record(rank, value);
                            break;
                        }
                    }
                }

                continue;
            }

            foreach ((SnapshotRegistryEntry entry, HashRank rank) in legacyMatches)
            {
                GetOrAddAccumulator(accumulators, entry).Record(rank, value);
            }
        }

        Dictionary<SnapshotRegistryEntry, ResolvedExpectedHash> resolved = [];
        foreach ((SnapshotRegistryEntry entry, EntryHashAccumulator acc) in accumulators)
        {
            if (acc.TryFinalize(out ResolvedExpectedHash final))
            {
                resolved[entry] = final;
            }
        }

        return resolved;
    }

    private static EntryHashAccumulator GetOrAddAccumulator(
        Dictionary<SnapshotRegistryEntry, EntryHashAccumulator> map,
        SnapshotRegistryEntry entry)
    {
        if (!map.TryGetValue(entry, out EntryHashAccumulator? acc))
        {
            acc = new EntryHashAccumulator();
            map[entry] = acc;
        }

        return acc;
    }

    private static HashRank RankLegacyExpectedKey(
        string key,
        SnapshotRegistryEntry entry,
        IReadOnlyList<SnapshotRegistryEntry> entries)
    {
        string requestedJoined = entry.RequestedPath + "\\" + entry.ValueName;
        string canonicalJoined = entry.CanonicalPath + "\\" + entry.ValueName;
        if (string.Equals(key, requestedJoined + "\\" + entry.View, StringComparison.OrdinalIgnoreCase)
            && LegacyJoinedIsUnique(requestedJoined, entry.View, entries))
        {
            return HashRank.ViewRequested;
        }

        if (string.Equals(key, canonicalJoined + "\\" + entry.View, StringComparison.OrdinalIgnoreCase)
            && LegacyJoinedIsUnique(canonicalJoined, entry.View, entries))
        {
            return HashRank.ViewCanonical;
        }

        if (ViewQualifiedLegacyOwns(key, entry, entries))
        {
            return HashRank.None;
        }

        if (string.Equals(key, requestedJoined, StringComparison.OrdinalIgnoreCase)
            && LegacyJoinedIsUnique(requestedJoined, view: null, entries))
        {
            return HashRank.PlainRequested;
        }

        if (string.Equals(key, canonicalJoined, StringComparison.OrdinalIgnoreCase)
            && LegacyJoinedIsUnique(canonicalJoined, view: null, entries))
        {
            return HashRank.PlainCanonical;
        }

        return HashRank.None;
    }

    private static HashRank RankParsedSelector(
        SnapshotRegistryEntry entry,
        ReadOnlySpan<char> keyPath,
        ReadOnlySpan<char> valueName,
        string? view)
    {
        if (!MemoryExtensions.Equals(entry.ValueName.AsSpan(), valueName, StringComparison.OrdinalIgnoreCase))
        {
            return HashRank.None;
        }

        if (view is not null && !string.Equals(entry.View, view, StringComparison.OrdinalIgnoreCase))
        {
            return HashRank.None;
        }

        bool requested = MemoryExtensions.Equals(entry.RequestedPath.AsSpan(), keyPath, StringComparison.OrdinalIgnoreCase);
        bool canonical = MemoryExtensions.Equals(entry.CanonicalPath.AsSpan(), keyPath, StringComparison.OrdinalIgnoreCase);
        if (!requested && !canonical)
        {
            return HashRank.None;
        }

        if (view is not null)
        {
            return requested ? HashRank.ViewRequested : HashRank.ViewCanonical;
        }

        return requested ? HashRank.PlainRequested : HashRank.PlainCanonical;
    }

    private static bool IsKeyNotFound(string? errorCode) =>
        string.Equals(errorCode, "key_not_found", StringComparison.Ordinal);

    private static bool LegacyJoinedIsUnique(string joined, string? view, IReadOnlyList<SnapshotRegistryEntry> entries)
    {
        string? path = null;
        string? name = null;
        string? seenView = null;
        foreach (SnapshotRegistryEntry candidate in entries)
        {
            string requested = candidate.RequestedPath + "\\" + candidate.ValueName;
            string canonical = candidate.CanonicalPath + "\\" + candidate.ValueName;
            if (!string.Equals(requested, joined, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(canonical, joined, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (view is not null && !string.Equals(candidate.View, view, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (path is null)
            {
                path = candidate.CanonicalPath;
                name = candidate.ValueName;
                seenView = candidate.View;
                continue;
            }

            if (!string.Equals(path, candidate.CanonicalPath, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(name, candidate.ValueName, StringComparison.OrdinalIgnoreCase)
                || (view is null && !string.Equals(seenView, candidate.View, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }
        }

        return path is not null;
    }

    /// <summary>
    ///     True when <paramref name="key" /> is the view-qualified legacy spelling of a different value.
    ///     <c>keyPath\Flag\32</c> then belongs to <c>Flag</c> in view 32, not to a value named <c>Flag\32</c>.
    /// </summary>
    private static bool ViewQualifiedLegacyOwns(
        string key,
        SnapshotRegistryEntry entry,
        IReadOnlyList<SnapshotRegistryEntry> entries)
    {
        foreach (SnapshotRegistryEntry candidate in entries)
        {
            if (string.Equals(candidate.CanonicalPath, entry.CanonicalPath, StringComparison.OrdinalIgnoreCase)
                && string.Equals(candidate.ValueName, entry.ValueName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(candidate.View, entry.View, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string requested = candidate.RequestedPath + "\\" + candidate.ValueName + "\\" + candidate.View;
            string canonical = candidate.CanonicalPath + "\\" + candidate.ValueName + "\\" + candidate.View;
            if (string.Equals(key, requested, StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, canonical, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private enum HashRank
    {
        None,
        PlainCanonical,
        PlainRequested,
        ViewCanonical,
        ViewRequested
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
        new(RegistryKind, entry.RequestedPath, entry.CanonicalPath, status, verified, false, sha256, error, differences, entry.ValueName, entry.View);

    private sealed record CapturedRegistry(SnapshotRegistryEntry Entry, byte[]? Data);

    private sealed record LiveRegistryValue(bool Exists, string? Type, string? Sha256, byte[]? Data)
    {
        public static LiveRegistryValue Absent() => new(false, null, null, null);
    }
}
