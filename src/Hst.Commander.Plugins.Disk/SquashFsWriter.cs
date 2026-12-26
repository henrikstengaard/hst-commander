using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Hst.Commander.Abstractions;

namespace Hst.Commander.Plugins.Disk;

/// <summary>
/// Writes entries of a volume as a SquashFS 4.0 file system compressed with xz, like mksquashfs -comp xz: blocks of
/// 128 KB compressed in parallel, files smaller than a block stored together in fragment blocks, files with the same
/// contents stored once, and names in UTF-8.
/// Only names, contents and modified dates are stored; everything is owned by root, with the permissions 755 for
/// directories and 644 for files. DiscUtils' SquashFileSystemBuilder isn't used, as it writes names in Latin-1, can't
/// write files starting after 4 GB or large directories and compresses one block at a time.
/// </summary>
/// <remarks>
/// The file system is the superblock, the data and fragment blocks, and tables in metadata blocks of 8 KB: the inodes,
/// the directory listings, the fragments and the ids. See https://dr-emann.github.io/squashfs/ and fs/squashfs in Linux.
/// </remarks>
internal sealed class SquashFsWriter
{
    internal const int BlockSize = XzBlockEncoder.MaxBlockSize;
    private const int BlockSizeLog2 = 17;
    private const int SuperblockSize = 96;
    private const int MetadataBlockSize = 8 * 1024;

    /// <summary>The size of the file is padded to this, so it can be used as a block device.</summary>
    private const int PaddingSize = 4 * 1024;

    /// <summary>Bit of the size of a data or fragment block that isn't compressed.</summary>
    private const uint UncompressedBlock = 1 << 24;

    /// <summary>Bit of the size of a metadata block that isn't compressed.</summary>
    private const ushort UncompressedMetadata = 1 << 15;

    private const uint NoFragment = 0xFFFFFFFF;
    private const uint NoAttributes = 0xFFFFFFFF;
    private const ushort XzCompression = 4;
    private const ushort NoAttributesFlag = 0x200;

    /// <summary>Flag telling that files with the same contents are stored once, only informational.</summary>
    private const ushort DuplicatesFlag = 0x40;

    /// <summary>
    /// Most blocks of a possible duplicate kept in memory (16 MB) while it's compared. A larger file that turns out to
    /// be different is read again.
    /// </summary>
    private const int MaxHeldBlocks = 128;

    private const ushort DirectoryType = 1;
    private const ushort FileType = 2;
    private const ushort ExtendedDirectoryType = 8;
    private const ushort ExtendedFileType = 9;
    private const ushort DirectoryMode = 0x1ED; // 755
    private const ushort FileMode = 0x1A4; // 644

    /// <summary>Longest name in bytes and most entries after a header in a directory listing, limits of Linux.</summary>
    private const int MaxNameLength = 256;

    private const int MaxEntriesPerHeader = 256;

    /// <summary>
    /// Added to the size of a directory listing in its inode, for "." and "..", which aren't stored.
    /// </summary>
    private const int DirectorySizeOffset = 3;

    private static readonly TimeSpan ReportInterval = TimeSpan.FromMilliseconds(100);

    private readonly Stream _stream;
    private readonly IVolume? _source;
    private readonly IProgress<VolumeCreatorProgress>? _progress;
    private readonly CancellationToken _cancellationToken;
    private readonly uint _createdTime = ToUnixTime(DateTime.UtcNow);
    private readonly List<Node> _files = [];
    private readonly List<Fragment> _fragments = [];

    /// <summary>
    /// Listed sizes more than one file has, null for files without a size. Only these files can be duplicates, so others
    /// aren't hashed.
    /// </summary>
    private readonly HashSet<long?> _sharedSizes = [];

    /// <summary>Hashes of the beginnings of the stored files, one for each block.</summary>
    private readonly HashSet<ContentHash> _storedBeginnings = [];

    /// <summary>Stored files by the hash of their contents.</summary>
    private readonly Dictionary<ContentHash, Node> _storedFiles = [];

    /// <summary>Blocks being compressed, in the order they are written.</summary>
    private readonly Queue<PendingBlock> _pendingBlocks = new();

    private readonly int _maxHeldBlocks;
    private readonly int _maxPendingBlocks = Environment.ProcessorCount * 2;

    private byte[] _fragmentBuffer = ArrayPool<byte>.Shared.Rent(BlockSize);
    private int _fragmentLength;
    private int _fragmentFiles;
    private uint _inodeCount;

    private Node? _currentFile;
    private long _currentBytes;
    private long _completedBytes;
    private int _completedFiles;
    private long _totalBytes;
    private long _lastReport;

    internal SquashFsWriter(Stream stream, IVolume? source, IProgress<VolumeCreatorProgress>? progress,
        CancellationToken cancellationToken, int maxHeldBlocks = MaxHeldBlocks)
    {
        _maxHeldBlocks = maxHeldBlocks;
        _stream = stream;
        _source = source;
        _progress = progress;
        _cancellationToken = cancellationToken;
    }

    /// <summary>Writes a file system with entries of the source volume's current directory.</summary>
    /// <param name="stream">Empty, seekable stream to write to.</param>
    /// <param name="source">Volume to read the entries from, null for an empty file system.</param>
    /// <param name="entries">Entries in the current directory of the source volume.</param>
    /// <param name="progress">Receives the progress, at most every 100 ms and when a file is started.</param>
    /// <param name="cancellationToken"></param>
    /// <param name="maxHeldBlocks">Most blocks of a possible duplicate kept in memory, lower in tests.</param>
    internal static async Task WriteAsync(Stream stream, IVolume? source, IReadOnlyList<IEntry> entries,
        IProgress<VolumeCreatorProgress>? progress, CancellationToken cancellationToken,
        int maxHeldBlocks = MaxHeldBlocks)
    {
        var writer = new SquashFsWriter(stream, source, progress, cancellationToken, maxHeldBlocks);
        try
        {
            await writer.WriteAsync(entries);
        }
        finally
        {
            await writer.ReleaseAsync();
        }
    }

    private async Task WriteAsync(IReadOnlyList<IEntry> entries)
    {
        var root = new Node([], string.Empty, null, true);
        await AddChildrenAsync(root, [], entries);
        _totalBytes = _files.Sum(file => file.Size);
        _sharedSizes.UnionWith(_files.GroupBy(file => file.Entry?.Size).Where(group => group.Skip(1).Any())
            .Select(group => group.Key));

        // the superblock is written last, when the positions of the tables are known
        _stream.Position = 0;
        await _stream.WriteAsync(new byte[SuperblockSize], _cancellationToken);
        await WriteFilesAsync();

        var inodes = new MetadataWriter();
        var directories = new MetadataWriter();
        AssignInodeNumbers(root);
        WriteInodes(root, _inodeCount + 1, inodes, directories);

        var inodeTableStart = _stream.Position;
        await _stream.WriteAsync(inodes.Complete(), _cancellationToken);
        var directoryTableStart = _stream.Position;
        await _stream.WriteAsync(directories.Complete(), _cancellationToken);

        var fragmentTable = new MetadataWriter();
        foreach (var fragment in _fragments)
        {
            fragmentTable.WriteInt64(fragment.Start);
            fragmentTable.WriteUInt32(fragment.Size);
            fragmentTable.WriteUInt32(0);
        }

        var fragmentTableStart = await WriteIndexedTableAsync(fragmentTable);

        // the only id is root's, for both the user and group
        var idTable = new MetadataWriter();
        idTable.WriteUInt32(0);
        var idTableStart = await WriteIndexedTableAsync(idTable);
        var bytesUsed = _stream.Position;

        var padding = (PaddingSize - (int)(bytesUsed % PaddingSize)) % PaddingSize;
        await _stream.WriteAsync(new byte[padding], _cancellationToken);

        var superblock = new byte[SuperblockSize];
        var span = superblock.AsSpan();
        "hsqs"u8.CopyTo(span);
        BinaryPrimitives.WriteUInt32LittleEndian(span[4..], _inodeCount);
        BinaryPrimitives.WriteUInt32LittleEndian(span[8..], _createdTime);
        BinaryPrimitives.WriteUInt32LittleEndian(span[12..], BlockSize);
        BinaryPrimitives.WriteUInt32LittleEndian(span[16..], (uint)_fragments.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(span[20..], XzCompression);
        BinaryPrimitives.WriteUInt16LittleEndian(span[22..], BlockSizeLog2);
        BinaryPrimitives.WriteUInt16LittleEndian(span[24..], NoAttributesFlag | DuplicatesFlag);
        BinaryPrimitives.WriteUInt16LittleEndian(span[26..], 1); // ids
        BinaryPrimitives.WriteUInt16LittleEndian(span[28..], 4); // version 4.0
        BinaryPrimitives.WriteUInt16LittleEndian(span[30..], 0);
        BinaryPrimitives.WriteInt64LittleEndian(span[32..], ToReference(root.InodePosition));
        BinaryPrimitives.WriteInt64LittleEndian(span[40..], bytesUsed);
        BinaryPrimitives.WriteInt64LittleEndian(span[48..], idTableStart);
        BinaryPrimitives.WriteInt64LittleEndian(span[56..], -1); // extended attributes
        BinaryPrimitives.WriteInt64LittleEndian(span[64..], inodeTableStart);
        BinaryPrimitives.WriteInt64LittleEndian(span[72..], directoryTableStart);
        BinaryPrimitives.WriteInt64LittleEndian(span[80..], fragmentTableStart);
        BinaryPrimitives.WriteInt64LittleEndian(span[88..], -1); // table of inodes for NFS
        _stream.Position = 0;
        await _stream.WriteAsync(superblock, _cancellationToken);
        await _stream.FlushAsync(_cancellationToken);
    }

    /// <summary>Reference to an inode: the position of its metadata block and, in the low 16 bits, its offset in it.</summary>
    private static long ToReference(MetadataPosition position) => (position.Block << 16) + position.Offset;

    /// <summary>Waits for the blocks still being compressed after an error, as they use rented buffers.</summary>
    private async Task ReleaseAsync()
    {
        while (_pendingBlocks.TryDequeue(out var block))
        {
            await block.Compressed.ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.None,
                TaskScheduler.Default);
            ArrayPool<byte>.Shared.Return(block.Data);
        }

        ArrayPool<byte>.Shared.Return(_fragmentBuffer);
        _fragmentBuffer = [];
    }

    /// <summary>Adds the entries of a directory and everything in them, sorted as SquashFS stores them.</summary>
    private async Task AddChildrenAsync(Node directory, IReadOnlyList<string> path, IReadOnlyList<IEntry> entries)
    {
        foreach (var entry in entries)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (entry.Name.Equals(Paths.Parent, StringComparison.Ordinal))
            {
                continue;
            }

            var node = new Node(GetNameBytes(entry.Name), entry.Name, entry, entry.Type == EntryType.Container)
            {
                Directory = path
            };
            directory.Children.Add(node);
            if (!node.IsDirectory)
            {
                node.ReadOrder = _source!.GetReadOrder(entry.Name);
                _files.Add(node);
                continue;
            }

            await _source!.ChangeDirectory([entry.Name], _cancellationToken);
            var childEntries = new List<IEntry>();
            await foreach (var childEntry in _source.ListEntries(_cancellationToken))
            {
                childEntries.Add(childEntry);
            }

            await AddChildrenAsync(node, [..path, entry.Name], childEntries);
            await _source.ChangeDirectory([Paths.Parent], _cancellationToken);
        }

        // Linux stops searching a directory at the first name sorted after the one it searches for
        directory.Children.Sort((x, y) => x.NameBytes.AsSpan().SequenceCompareTo(y.NameBytes));
    }

    private static byte[] GetNameBytes(string name)
    {
        var bytes = Encoding.UTF8.GetBytes(name);
        if (bytes.Length is 0 or > MaxNameLength || bytes.AsSpan().ContainsAny((byte)'/', (byte)0))
        {
            throw new IOException(bytes.Length > MaxNameLength
                ? $"Name '{name}' is longer than {MaxNameLength} bytes, the maximum of SquashFS"
                : $"Name '{name}' can't be stored in SquashFS");
        }

        return bytes;
    }

    /// <summary>
    /// Writes the data of the files, in the order the source stores them (e.g. in a solid archive, see
    /// <see cref="IVolume.GetReadOrder" />).
    /// </summary>
    private async Task WriteFilesAsync()
    {
        var directory = new List<string>();
        foreach (var file in _files.OrderBy(file => file.ReadOrder ?? long.MaxValue))
        {
            _cancellationToken.ThrowIfCancellationRequested();
            _currentFile = file;
            _currentBytes = 0;
            Report(true);

            await ChangeDirectoryAsync(directory, file.Directory);
            if (!await WriteFileAsync(file, _sharedSizes.Contains(file.Entry?.Size)))
            {
                _currentBytes = 0;
                await WriteFileAsync(file, false);
            }

            _completedFiles++;
        }

        await FlushFragmentsAsync();
        while (_pendingBlocks.Count > 0)
        {
            await WritePendingBlockAsync();
        }

        Report(true);
    }

    /// <summary>
    /// Writes the data of a file, unless a file with the same contents is stored already. As long as a file begins like
    /// a stored one, its blocks are held back instead of being compressed.
    /// </summary>
    /// <param name="file">File to write.</param>
    /// <param name="findDuplicate">
    /// Compare the file with the stored ones. When false, it's always stored.
    /// </param>
    /// <returns>
    /// False when nothing is written, as the file differs from the stored ones after more than
    /// <see cref="MaxHeldBlocks" />, so it has to be read again.
    /// </returns>
    private async Task<bool> WriteFileAsync(Node file, bool findDuplicate)
    {
        using var hash = _sharedSizes.Contains(file.Entry?.Size)
            ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256)
            : null;
        hash?.AppendData(BitConverter.GetBytes(file.Entry?.Size ?? -1));

        // the size is what is read, as a file may change while it's added
        file.Size = 0;
        var heldBlocks = new Queue<(byte[] Data, int Length)>();
        var isHolding = findDuplicate && hash != null;
        var isDropped = false;
        try
        {
            await using var stream = await _source!.OpenRead(file.Name, _cancellationToken);
            while (true)
            {
                var (data, length) = await ReadBlockAsync(stream);
                heldBlocks.Enqueue((data, length));
                _currentBytes += length;
                var isEnd = length < BlockSize;
                if (hash != null)
                {
                    hash.AppendData(data, 0, length);
                    var contentHash = ContentHash.From(hash);
                    if (isHolding && isEnd && _currentBytes > 0 &&
                        _storedFiles.TryGetValue(contentHash, out var storedFile))
                    {
                        file.DuplicateOf = storedFile;
                        file.Size = _currentBytes;
                        _completedBytes += _currentBytes;
                        return true;
                    }

                    isHolding = isHolding && !isEnd && _storedBeginnings.Contains(contentHash);
                    if (!isHolding && !isDropped)
                    {
                        _storedBeginnings.Add(contentHash);
                        if (isEnd)
                        {
                            _storedFiles.TryAdd(contentHash, file);
                        }
                    }
                }

                if (isHolding)
                {
                    isDropped |= heldBlocks.Count > _maxHeldBlocks;
                    if (isDropped)
                    {
                        ReturnBlocks(heldBlocks);
                    }

                    Report(false);
                    continue;
                }

                if (isDropped)
                {
                    return false;
                }

                while (heldBlocks.TryDequeue(out var block))
                {
                    await StoreBlockAsync(file, block.Data, block.Length);
                }

                if (isEnd)
                {
                    return true;
                }
            }
        }
        finally
        {
            ReturnBlocks(heldBlocks);
        }
    }

    private static void ReturnBlocks(Queue<(byte[] Data, int Length)> blocks)
    {
        while (blocks.TryDequeue(out var block))
        {
            ArrayPool<byte>.Shared.Return(block.Data);
        }
    }

    /// <summary>Reads a block into a rented buffer, shorter than <see cref="BlockSize" /> only at the end.</summary>
    private async Task<(byte[] Data, int Length)> ReadBlockAsync(Stream stream)
    {
        var data = ArrayPool<byte>.Shared.Rent(BlockSize);
        try
        {
            return (data, await stream.ReadAtLeastAsync(data.AsMemory(0, BlockSize), BlockSize, false,
                _cancellationToken));
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(data);
            throw;
        }
    }

    /// <summary>Stores the next block of a file, as a fragment when it's the whole file and smaller than a block.</summary>
    /// <param name="file">File to store the block of.</param>
    /// <param name="data">Rented buffer with the block, returned when it's stored.</param>
    /// <param name="length">Length of the block, 0 at the end of a file with only whole blocks.</param>
    private async Task StoreBlockAsync(Node file, byte[] data, int length)
    {
        var isFragment = length < BlockSize && file.Size == 0;
        file.Size += length;
        if (length == 0 || isFragment)
        {
            if (length > 0)
            {
                await AddFragmentAsync(file, data, length);
            }

            ArrayPool<byte>.Shared.Return(data);
            return;
        }

        var index = file.BlockSizes.Count;
        file.BlockSizes.Add(0);
        await AddBlockAsync(data, length, (start, size) =>
        {
            file.BlockSizes[index] = size;
            if (index == 0)
            {
                file.Start = start;
            }
        });
    }

    private async Task AddFragmentAsync(Node file, byte[] data, int length)
    {
        if (_fragmentLength + length > BlockSize)
        {
            await FlushFragmentsAsync();
        }

        file.FragmentIndex = (uint)_fragments.Count;
        file.FragmentOffset = (uint)_fragmentLength;
        data.AsSpan(0, length).CopyTo(_fragmentBuffer.AsSpan(_fragmentLength));
        _fragmentLength += length;
        _fragmentFiles++;
    }

    private async Task FlushFragmentsAsync()
    {
        if (_fragmentFiles == 0)
        {
            return;
        }

        var fragment = new Fragment();
        _fragments.Add(fragment);
        var (data, length) = (_fragmentBuffer, _fragmentLength);
        _fragmentBuffer = ArrayPool<byte>.Shared.Rent(BlockSize);
        _fragmentLength = 0;
        _fragmentFiles = 0;
        await AddBlockAsync(data, length, (start, size) => (fragment.Start, fragment.Size) = (start, size));
    }

    /// <summary>
    /// Starts compressing a block, writing finished blocks before it when many are waiting.
    /// </summary>
    /// <param name="data">Rented buffer with the block, returned when it's written.</param>
    /// <param name="length">Length of the block.</param>
    /// <param name="written">Gets the position of the block and its size as stored in the tables.</param>
    private async Task AddBlockAsync(byte[] data, int length, Action<long, uint> written)
    {
        _pendingBlocks.Enqueue(new PendingBlock(data, length, Task.Run(() => XzBlockEncoder.Encode(data, length)),
            written));
        while (_pendingBlocks.Count > _maxPendingBlocks ||
               (_pendingBlocks.TryPeek(out var block) && block.Compressed.IsCompleted))
        {
            await WritePendingBlockAsync();
        }
    }

    private async Task WritePendingBlockAsync()
    {
        _cancellationToken.ThrowIfCancellationRequested();

        // stays in the queue until it's written, so its buffer is returned when writing fails
        var block = _pendingBlocks.Peek();
        var compressed = await block.Compressed;
        var isCompressed = compressed.Length < block.Length;
        var start = _stream.Position;
        await _stream.WriteAsync(isCompressed ? compressed : block.Data.AsMemory(0, block.Length),
            _cancellationToken);
        block.Written(start, isCompressed ? (uint)compressed.Length : (uint)block.Length | UncompressedBlock);

        _pendingBlocks.Dequeue();
        ArrayPool<byte>.Shared.Return(block.Data);
        _completedBytes += block.Length;
        Report(false);
    }

    private void Report(bool force)
    {
        if (_progress == null || _currentFile == null ||
            (!force && System.Diagnostics.Stopwatch.GetElapsedTime(_lastReport) < ReportInterval))
        {
            return;
        }

        _lastReport = System.Diagnostics.Stopwatch.GetTimestamp();
        _progress.Report(new VolumeCreatorProgress(_currentFile.Name, _currentBytes,
            Math.Max(_currentFile.Entry?.Size ?? 0, _currentBytes), _completedBytes,
            Math.Max(_totalBytes, _completedBytes), _completedFiles, _files.Count));
    }

    /// <summary>Changes the source from a directory to another, both relative to the directory of the entries.</summary>
    private async Task ChangeDirectoryAsync(List<string> current, IReadOnlyList<string> directory)
    {
        if (current.SequenceEqual(directory))
        {
            return;
        }

        var common = current.Zip(directory).TakeWhile(pair => pair.First == pair.Second).Count();
        await _source!.ChangeDirectory(
            [..Enumerable.Repeat(Paths.Parent, current.Count - common), ..directory.Skip(common)], _cancellationToken);
        current.Clear();
        current.AddRange(directory);
    }

    /// <summary>
    /// Numbers the inodes from 1, the children of a directory after each other, as a directory listing stores the
    /// numbers as small differences.
    /// </summary>
    private void AssignInodeNumbers(Node root)
    {
        root.InodeNumber = ++_inodeCount;
        var directories = new Queue<Node>([root]);
        while (directories.TryDequeue(out var directory))
        {
            foreach (var child in directory.Children)
            {
                child.InodeNumber = ++_inodeCount;
                if (child.IsDirectory)
                {
                    directories.Enqueue(child);
                }
            }
        }
    }

    /// <summary>
    /// Writes the inodes of everything in a directory, its listing with the positions of their inodes, and its inode.
    /// </summary>
    private void WriteInodes(Node directory, uint parentInodeNumber, MetadataWriter inodes, MetadataWriter directories)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        foreach (var child in directory.Children)
        {
            if (child.IsDirectory)
            {
                WriteInodes(child, directory.InodeNumber, inodes, directories);
            }
            else
            {
                child.InodePosition = inodes.Position;
                WriteFileInode(child, inodes);
            }
        }

        var listingPosition = directories.Position;
        var listingSize = WriteListing(directory.Children, directories);
        directory.InodePosition = inodes.Position;
        WriteDirectoryInode(directory, parentInodeNumber, listingPosition, listingSize, inodes);
    }

    private void WriteInodeHeader(Node node, ushort type, ushort mode, MetadataWriter inodes)
    {
        inodes.WriteUInt16(type);
        inodes.WriteUInt16(mode);
        inodes.WriteUInt16(0); // index of the user id
        inodes.WriteUInt16(0); // index of the group id
        inodes.WriteUInt32(node.Entry?.ModifiedDate is { } modifiedDate ? ToUnixTime(modifiedDate) : _createdTime);
        inodes.WriteUInt32(node.InodeNumber);
    }

    /// <summary>Writes the inode of a file, extended when its position or size doesn't fit in 32 bits.</summary>
    internal void WriteFileInode(Node file, MetadataWriter inodes)
    {
        // positions are only known now, as the blocks of the stored file may be written after finding its duplicate
        var stored = file.DuplicateOf ?? file;
        if (stored.Start > uint.MaxValue || file.Size > uint.MaxValue)
        {
            WriteInodeHeader(file, ExtendedFileType, FileMode, inodes);
            inodes.WriteInt64(stored.Start);
            inodes.WriteInt64(file.Size);
            inodes.WriteInt64(0); // bytes of blocks of zeros left out
            inodes.WriteUInt32(1); // links
            inodes.WriteUInt32(stored.FragmentIndex);
            inodes.WriteUInt32(stored.FragmentOffset);
            inodes.WriteUInt32(NoAttributes);
        }
        else
        {
            WriteInodeHeader(file, FileType, FileMode, inodes);
            inodes.WriteUInt32((uint)stored.Start);
            inodes.WriteUInt32(stored.FragmentIndex);
            inodes.WriteUInt32(stored.FragmentOffset);
            inodes.WriteUInt32((uint)file.Size);
        }

        foreach (var blockSize in stored.BlockSizes)
        {
            inodes.WriteUInt32(blockSize);
        }
    }

    /// <summary>Writes the inode of a directory, extended when the size of its listing doesn't fit in 16 bits.</summary>
    private void WriteDirectoryInode(Node directory, uint parentInodeNumber, MetadataPosition listingPosition,
        long listingSize, MetadataWriter inodes)
    {
        var links = (uint)(2 + directory.Children.Count(child => child.IsDirectory));
        var size = checked((uint)(listingSize + DirectorySizeOffset));
        if (size > ushort.MaxValue)
        {
            WriteInodeHeader(directory, ExtendedDirectoryType, DirectoryMode, inodes);
            inodes.WriteUInt32(links);
            inodes.WriteUInt32(size);
            inodes.WriteUInt32(checked((uint)listingPosition.Block));
            inodes.WriteUInt32(parentInodeNumber);
            inodes.WriteUInt16(0); // entries of an index of the listing
            inodes.WriteUInt16((ushort)listingPosition.Offset);
            inodes.WriteUInt32(NoAttributes);
        }
        else
        {
            WriteInodeHeader(directory, DirectoryType, DirectoryMode, inodes);
            inodes.WriteUInt32(checked((uint)listingPosition.Block));
            inodes.WriteUInt32(links);
            inodes.WriteUInt16((ushort)size);
            inodes.WriteUInt16((ushort)listingPosition.Offset);
            inodes.WriteUInt32(parentInodeNumber);
        }
    }

    /// <summary>
    /// Writes the listing of a directory: headers with the metadata block and number of an inode, each followed by up to
    /// 256 entries whose inodes are in that block and have a number close to it.
    /// </summary>
    private static long WriteListing(List<Node> children, MetadataWriter directories)
    {
        var size = 0L;
        for (var index = 0; index < children.Count;)
        {
            var first = children[index];
            var count = 1;
            while (index + count < children.Count && count < MaxEntriesPerHeader &&
                   children[index + count].InodePosition.Block == first.InodePosition.Block &&
                   (long)children[index + count].InodeNumber - first.InodeNumber is >= short.MinValue and <= short.MaxValue)
            {
                count++;
            }

            directories.WriteUInt32((uint)(count - 1));
            directories.WriteUInt32(checked((uint)first.InodePosition.Block));
            directories.WriteUInt32(first.InodeNumber);
            size += 12;
            foreach (var child in children.GetRange(index, count))
            {
                directories.WriteUInt16((ushort)child.InodePosition.Offset);
                directories.WriteUInt16((ushort)(short)((long)child.InodeNumber - first.InodeNumber));
                directories.WriteUInt16(child.IsDirectory ? DirectoryType : FileType);
                directories.WriteUInt16((ushort)(child.NameBytes.Length - 1));
                directories.Write(child.NameBytes);
                size += 8 + child.NameBytes.Length;
            }

            index += count;
        }

        return size;
    }

    /// <summary>
    /// Writes a table followed by the positions of its metadata blocks, returning where those are, which is the
    /// position of the table in the superblock.
    /// </summary>
    private async Task<long> WriteIndexedTableAsync(MetadataWriter table)
    {
        var tableStart = _stream.Position;
        await _stream.WriteAsync(table.Complete(), _cancellationToken);
        var indexStart = _stream.Position;
        var index = new byte[table.BlockStarts.Count * 8];
        for (var block = 0; block < table.BlockStarts.Count; block++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(index.AsSpan(block * 8), tableStart + table.BlockStarts[block]);
        }

        await _stream.WriteAsync(index, _cancellationToken);
        return indexStart;
    }

    /// <summary>Seconds since 1970 in UTC as an unsigned 32-bit number (until 2106), the nearest for other dates.</summary>
    private static uint ToUnixTime(DateTime date) => (uint)Math.Clamp(
        new DateTimeOffset(date.Kind == DateTimeKind.Local
            ? date.ToUniversalTime()
            : DateTime.SpecifyKind(date, DateTimeKind.Utc)).ToUnixTimeSeconds(), 0, uint.MaxValue);

    /// <summary>File or directory to write.</summary>
    internal sealed class Node(byte[] nameBytes, string name, IEntry? entry, bool isDirectory)
    {
        public byte[] NameBytes { get; } = nameBytes;
        public string Name { get; } = name;
        public IEntry? Entry { get; } = entry;
        public bool IsDirectory { get; } = isDirectory;
        public List<Node> Children { get; } = [];

        /// <summary>Directory of the entry relative to the directory of the entries written.</summary>
        public IReadOnlyList<string> Directory { get; init; } = [];

        public long? ReadOrder { get; set; }

        /// <summary>File stored with the same contents, whose blocks or fragment this file uses, null when stored.</summary>
        public Node? DuplicateOf { get; set; }

        public uint InodeNumber { get; set; }
        public MetadataPosition InodePosition { get; set; }

        /// <summary>Size of a file, the size listed until it's written.</summary>
        public long Size { get; set; } = Math.Max(0, entry?.Size ?? 0);

        /// <summary>Position of the first block of a file, 0 when it has none.</summary>
        public long Start { get; set; }

        public List<uint> BlockSizes { get; } = [];
        public uint FragmentIndex { get; set; } = NoFragment;
        public uint FragmentOffset { get; set; }
    }

    /// <summary>SHA-256 of the listed size and contents of a file, or of its beginning.</summary>
    private readonly record struct ContentHash(UInt128 First, UInt128 Last)
    {
        public static ContentHash From(IncrementalHash hash)
        {
            Span<byte> bytes = stackalloc byte[SHA256.HashSizeInBytes];
            hash.GetCurrentHash(bytes);
            return new ContentHash(BinaryPrimitives.ReadUInt128LittleEndian(bytes),
                BinaryPrimitives.ReadUInt128LittleEndian(bytes[16..]));
        }
    }

    private sealed class Fragment
    {
        public long Start { get; set; }
        public uint Size { get; set; }
    }

    private sealed record PendingBlock(byte[] Data, int Length, Task<byte[]> Compressed, Action<long, uint> Written);

    /// <summary>Position in a table: of the metadata block in the compressed table, and in the uncompressed block.</summary>
    internal readonly record struct MetadataPosition(long Block, int Offset);

    /// <summary>Table stored in metadata blocks of 8 KB, each compressed after a 16-bit size.</summary>
    internal sealed class MetadataWriter
    {
        private readonly MemoryStream _output = new();
        private readonly byte[] _block = new byte[MetadataBlockSize];
        private int _length;

        /// <summary>Positions of the metadata blocks in the table.</summary>
        public List<long> BlockStarts { get; } = [];

        public MetadataPosition Position => new(_output.Position, _length);

        public void WriteUInt16(ushort value)
        {
            Span<byte> bytes = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(bytes, value);
            Write(bytes);
        }

        public void WriteUInt32(uint value)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
            Write(bytes);
        }

        public void WriteInt64(long value)
        {
            Span<byte> bytes = stackalloc byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
            Write(bytes);
        }

        public void Write(ReadOnlySpan<byte> data)
        {
            while (data.Length > 0)
            {
                var length = Math.Min(data.Length, MetadataBlockSize - _length);
                data[..length].CopyTo(_block.AsSpan(_length));
                data = data[length..];
                _length += length;
                if (_length == MetadataBlockSize)
                {
                    WriteBlock();
                }
            }
        }

        /// <summary>Writes the last block and returns the table.</summary>
        public ReadOnlyMemory<byte> Complete()
        {
            if (_length > 0)
            {
                WriteBlock();
            }

            return _output.GetBuffer().AsMemory(0, (int)_output.Length);
        }

        private void WriteBlock()
        {
            BlockStarts.Add(_output.Position);
            var compressed = XzBlockEncoder.Encode(_block, _length);
            var isCompressed = compressed.Length < _length;
            Span<byte> header = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(header,
                isCompressed ? (ushort)compressed.Length : (ushort)(_length | UncompressedMetadata));
            _output.Write(header);
            _output.Write(isCompressed ? compressed : _block.AsSpan(0, _length));
            _length = 0;
        }
    }
}
