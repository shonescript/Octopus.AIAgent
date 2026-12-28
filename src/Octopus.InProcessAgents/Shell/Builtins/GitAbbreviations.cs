using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using LibGit2Sharp;

namespace Octopus.FreeHand.Shell;

internal static partial class GitCommands
{
    private static string Abbreviate(Repository repository, ObjectId id, int width)
    {
        if (id == ObjectId.Zero) return id.ToString(width);
        // libgit2's short-id helper expects a numeric core.abbrev. Resolve prefixes ourselves to
        // support "auto" and "no" and to disambiguate worktree blobs that are not in the object store.
        for (var length = width; length < id.Sha.Length; length++)
        {
            var prefix = id.ToString(length);
            try
            {
                if (repository.Lookup(prefix) is not { } match || match.Id == id) return prefix;
            }
            catch (AmbiguousSpecificationException)
            {
                // Try the next digit.
            }
        }
        return id.Sha;
    }

    private static int AbbreviationLength(Repository repository)
    {
        var value = repository.Config.GetValueOrDefault("core.abbrev", "auto");
        if (value.Equals("auto", StringComparison.OrdinalIgnoreCase)) return EstimateAbbreviationLength(repository.Info.Path);
        if (value.Equals("no", StringComparison.OrdinalIgnoreCase) || value.Equals("false", StringComparison.OrdinalIgnoreCase)
            || value.Equals("off", StringComparison.OrdinalIgnoreCase) || value == "0")
        {
            return ObjectId.Zero.Sha.Length;
        }
        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var length) && length >= 4 && length <= ObjectId.Zero.Sha.Length)
        {
            return length;
        }
        throw new LibGit2SharpException("invalid value for core.abbrev");
    }

    // Git's automatic width grows one hexadecimal digit each time the estimated number of objects quadruples.
    // The pack index fanout table gives this estimate without enumerating or decompressing objects.
    internal static int EstimateAbbreviationLength(string gitDirectory)
    {
        var count = 0UL;
        try
        {
            var commonFile = Path.Combine(gitDirectory, "commondir");
            if (File.Exists(commonFile))
            {
                gitDirectory = Path.GetFullPath(File.ReadAllText(commonFile).Trim(), gitDirectory);
            }
            var packs = Path.Combine(gitDirectory, "objects", "pack");
            if (!Directory.Exists(packs)) return 7;
            foreach (var index in Directory.EnumerateFiles(packs, "pack-*.idx"))
            {
                count += PackObjectCount(index);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Repacking can replace the directory while estimating. Unique-prefix checks still apply.
        }
        return Math.Max(7, BitOperations.Log2(count) / 2 + 1);
    }

    private static uint PackObjectCount(string index)
    {
        try
        {
            using var file = new FileStream(index, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
            Span<byte> header = stackalloc byte[8 + 256 * sizeof(uint)];
            file.ReadExactly(header[..8]);
            var versioned = BinaryPrimitives.ReadUInt32BigEndian(header) == 0xff744f63;
            if (versioned && BinaryPrimitives.ReadUInt32BigEndian(header[4..]) != 2) return 0;
            var tableEnd = versioned ? header.Length : header.Length - 8;
            file.ReadExactly(header[8..tableEnd]);
            return BinaryPrimitives.ReadUInt32BigEndian(header[(tableEnd - sizeof(uint))..]);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }
}
