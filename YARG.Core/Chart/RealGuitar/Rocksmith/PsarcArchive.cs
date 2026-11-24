using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace YARG.Core.Chart.RealGuitar.Rocksmith
{
    /// <summary>
    /// Read-only access to a Rocksmith 2014 PSARC archive (as produced for CDLC by the community toolkits).
    /// </summary>
    /// <remarks>
    /// Layout (big-endian): 32-byte header, then a table of contents that is AES-256-CFB encrypted
    /// with a well-known key, followed by a table of compressed block sizes. Entry data is stored
    /// as a sequence of zlib (or raw) blocks. Entry 0 is the manifest: a newline-separated list of
    /// the names of the remaining entries.
    /// </remarks>
    public sealed class PsarcArchive : IDisposable
    {
        private static readonly byte[] TocKey =
        {
            0xC5, 0x3D, 0xB2, 0x38, 0x70, 0xA1, 0xA2, 0xF7, 0x1C, 0xAE, 0x64, 0x06, 0x1F, 0xDD, 0x0E, 0x11,
            0x57, 0x30, 0x9D, 0xC8, 0x52, 0x04, 0xD4, 0xC5, 0xBF, 0xDF, 0x25, 0x09, 0x0D, 0xF2, 0x57, 0x2C,
        };

        private const int HEADER_LENGTH = 32;
        private const uint FLAG_ENCRYPTED_TOC = 4;

        private readonly struct TocEntry
        {
            public readonly uint ZIndexBegin;
            public readonly long Length;
            public readonly long Offset;

            public TocEntry(uint zIndexBegin, long length, long offset)
            {
                ZIndexBegin = zIndexBegin;
                Length = length;
                Offset = offset;
            }
        }

        private readonly Stream _stream;
        private readonly bool _ownsStream;
        private readonly uint _blockSize;
        private readonly uint[] _blockSizes;
        private readonly List<TocEntry> _entries = new();
        private readonly Dictionary<string, int> _nameToIndex = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Names of every file in the archive (excluding the manifest).</summary>
        public IReadOnlyList<string> FileNames { get; }

        public PsarcArchive(string path)
            : this(File.OpenRead(path), true)
        {
        }

        public PsarcArchive(Stream stream, bool ownsStream = false)
        {
            _stream = stream;
            _ownsStream = ownsStream;

            var header = ReadExactly(_stream, HEADER_LENGTH);
            if (Encoding.ASCII.GetString(header, 0, 4) != "PSAR")
                throw new InvalidDataException("Not a PSARC archive (bad magic).");
            if (Encoding.ASCII.GetString(header, 8, 4) != "zlib")
                throw new NotSupportedException("Unsupported PSARC compression method.");

            uint tocLength = ReadUInt32BE(header, 12);
            uint tocEntrySize = ReadUInt32BE(header, 16);
            uint tocEntryCount = ReadUInt32BE(header, 20);
            _blockSize = ReadUInt32BE(header, 24);
            uint archiveFlags = ReadUInt32BE(header, 28);

            var toc = ReadExactly(_stream, (int) tocLength - HEADER_LENGTH);
            if (archiveFlags == FLAG_ENCRYPTED_TOC)
                toc = DecryptCfb(toc, TocKey);

            // Table of contents entries: 16-byte MD5 of the name, uint32 first block index,
            // 40-bit plain length, 40-bit offset.
            int pos = 0;
            for (int i = 0; i < tocEntryCount; i++)
            {
                uint zIndex = ReadUInt32BE(toc, pos + 16);
                long length = ReadUInt40BE(toc, pos + 20);
                long offset = ReadUInt40BE(toc, pos + 25);
                _entries.Add(new TocEntry(zIndex, length, offset));
                pos += (int) tocEntrySize;
            }

            // Block size table. Each size is as wide as needed to hold the block size (2 bytes for 64KB).
            int sizeWidth = 1;
            while ((1L << (8 * sizeWidth)) < _blockSize)
                sizeWidth++;

            int blockCount = (toc.Length - pos) / sizeWidth;
            _blockSizes = new uint[blockCount];
            for (int i = 0; i < blockCount; i++)
            {
                uint value = 0;
                for (int b = 0; b < sizeWidth; b++)
                    value = (value << 8) | toc[pos++];
                _blockSizes[i] = value;
            }

            // Entry 0 is the manifest of names
            var manifest = Encoding.ASCII.GetString(ExtractEntry(0));
            var names = manifest.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
            var fileNames = new List<string>(names.Length);
            for (int i = 0; i < names.Length; i++)
            {
                string name = names[i].TrimEnd('\r');
                fileNames.Add(name);
                _nameToIndex[name] = i + 1;
            }
            FileNames = fileNames;
        }

        public bool Contains(string name) => _nameToIndex.ContainsKey(name);

        /// <summary>Returns the uncompressed bytes of the named entry.</summary>
        public byte[] Extract(string name)
        {
            if (!_nameToIndex.TryGetValue(name, out int index))
                throw new FileNotFoundException($"'{name}' was not found in the PSARC archive.");
            return ExtractEntry(index);
        }

        private byte[] ExtractEntry(int index)
        {
            var entry = _entries[index];
            using var output = new MemoryStream((int) entry.Length);

            _stream.Position = entry.Offset;
            int zIndex = (int) entry.ZIndexBegin;

            while (output.Length < entry.Length)
            {
                uint size = _blockSizes[zIndex++];
                if (size == 0)
                {
                    // A size of zero means a full, uncompressed block
                    var raw = ReadExactly(_stream, (int) _blockSize);
                    output.Write(raw, 0, raw.Length);
                    continue;
                }

                var block = ReadExactly(_stream, (int) size);
                if (!TryInflateZlib(block, output))
                    output.Write(block, 0, block.Length);
            }

            var data = output.ToArray();
            if (data.Length != entry.Length)
                Array.Resize(ref data, (int) entry.Length);
            return data;
        }

        /// <summary>
        /// Inflates a zlib-wrapped block. Blocks are not flagged as compressed, so a block that merely
        /// starts with a zlib-like header but fails to inflate is treated as raw data.
        /// </summary>
        internal static bool TryInflateZlib(byte[] block, Stream output)
        {
            if (block.Length < 2 || block[0] != 0x78)
                return false;

            long start = output.Position;
            try
            {
                // Skip the 2-byte zlib header; DeflateStream handles the raw deflate data.
                using var input = new MemoryStream(block, 2, block.Length - 2);
                using var deflate = new DeflateStream(input, CompressionMode.Decompress);
                deflate.CopyTo(output);
                return true;
            }
            catch (InvalidDataException)
            {
                output.SetLength(start);
                output.Position = start;
                return false;
            }
        }

        /// <summary>AES-256 in CFB mode with 128-bit feedback and a zero IV, implemented over ECB.</summary>
        private static byte[] DecryptCfb(byte[] data, byte[] key)
        {
            using var aes = Aes.Create();
            aes.Mode = CipherMode.ECB;
            aes.Padding = PaddingMode.None;
            using var encryptor = aes.CreateEncryptor(key, null);

            var result = new byte[data.Length];
            var feedback = new byte[16];
            var keystream = new byte[16];

            for (int offset = 0; offset < data.Length; offset += 16)
            {
                encryptor.TransformBlock(feedback, 0, 16, keystream, 0);
                int count = Math.Min(16, data.Length - offset);
                for (int i = 0; i < count; i++)
                {
                    result[offset + i] = (byte) (data[offset + i] ^ keystream[i]);
                    feedback[i] = data[offset + i];
                }
            }

            return result;
        }

        private static byte[] ReadExactly(Stream stream, int count)
        {
            var buffer = new byte[count];
            int read = 0;
            while (read < count)
            {
                int n = stream.Read(buffer, read, count - read);
                if (n == 0)
                    throw new EndOfStreamException("Unexpected end of PSARC data.");
                read += n;
            }
            return buffer;
        }

        private static uint ReadUInt32BE(byte[] b, int i)
            => (uint) (b[i] << 24 | b[i + 1] << 16 | b[i + 2] << 8 | b[i + 3]);

        private static long ReadUInt40BE(byte[] b, int i)
            => (long) b[i] << 32 | (long) b[i + 1] << 24 | (long) b[i + 2] << 16 | (long) b[i + 3] << 8 | b[i + 4];

        public void Dispose()
        {
            if (_ownsStream)
                _stream.Dispose();
        }
    }
}
