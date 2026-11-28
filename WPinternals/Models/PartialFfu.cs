// A partial FFU holds only some parts of an FFU-image: the headers, the partition table and the small partitions.
// That is all that unlocking and Mass Storage mode read, and it is about 1% of the image.
//
// It is a file type of its own on purpose. The parts are not kept at their place in a file of the full size,
// because such a file would pass for a complete FFU-image, in this tool and in any other, and flashing it would
// stop halfway. A partial FFU does not start like an FFU-image, so nothing takes it for one.
//
// Layout, all numbers little-endian:
//   16 bytes   "WPI-PARTIAL-FFU" and a zero
//   uint32     version (1)
//   uint32     number of parts
//   uint64     size of the complete FFU-image
//   per part:  uint64 offset in the complete FFU-image, uint64 length
//   then the data of the parts, in the same order

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using WPinternals.HelperClasses;

namespace WPinternals
{
    internal static class PartialFfu
    {
        internal const string Extension = ".ffupart";
        internal const string NotCompleteMessage = "This FFU-image was only downloaded in part";
        internal const string NotCompleteSubMessage = "It holds what unlocking and Mass Storage mode need, but not the complete ROM. To flash or dump the ROM, untick the option for partial downloads in the \"Download\" section and download the FFU-image again.";

        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("WPI-PARTIAL-FFU\0");
        private const uint Version = 1;
        private const int MaxParts = 4096;

        internal static bool IsPartialFfu(string Path)
        {
            try
            {
                using FileStream File = new(Path, FileMode.Open, FileAccess.Read, FileShare.Read);
                byte[] Start = new byte[Magic.Length];
                return (File.Read(Start, 0, Start.Length) == Start.Length) && Start.SequenceEqual(Magic);
            }
            catch (IOException)
            {
                return false;
            }
        }

        // For everything that needs the complete image. Call it before anything is sent to a phone.
        internal static void ThrowIfPartial(string Path)
        {
            if (IsPartialFfu(Path))
            {
                throw new WPinternalsException(NotCompleteMessage, NotCompleteSubMessage);
            }
        }

        internal static void ThrowIfPartial(FFU FFU)
        {
            if (FFU.IsPartial)
            {
                throw new WPinternalsException(NotCompleteMessage, NotCompleteSubMessage);
            }
        }

        internal static void Write(string Path, long CompleteSize, List<(long Offset, byte[] Data)> Parts)
        {
            using FileStream File = new(Path, FileMode.Create, FileAccess.Write);
            using BinaryWriter Writer = new(File);

            Writer.Write(Magic);
            Writer.Write(Version);
            Writer.Write((uint)Parts.Count);
            Writer.Write(CompleteSize);

            foreach ((long Offset, byte[] Data) in Parts)
            {
                Writer.Write(Offset);
                Writer.Write((long)Data.Length);
            }

            foreach ((long _, byte[] Data) in Parts)
            {
                Writer.Write(Data);
            }
        }

        // Reads the list of parts. DataAt is where the data of a part starts in the partial FFU itself.
        internal static List<(long Offset, long Length, long DataAt)> ReadIndex(Stream File, out long CompleteSize)
        {
            using BinaryReader Reader = new(File, Encoding.ASCII, true);

            File.Position = 0;
            if (!Reader.ReadBytes(Magic.Length).SequenceEqual(Magic))
            {
                throw new BadImageFormatException("Not a partial FFU");
            }

            if (Reader.ReadUInt32() != Version)
            {
                throw new BadImageFormatException("This partial FFU was made by a newer version");
            }

            uint Count = Reader.ReadUInt32();
            CompleteSize = Reader.ReadInt64();
            if ((Count == 0) || (Count > MaxParts) || (CompleteSize <= 0))
            {
                throw new BadImageFormatException("Damaged partial FFU");
            }

            List<(long Offset, long Length, long DataAt)> Parts = [];
            long DataAt = File.Position + (Count * 16L);
            long End = 0;
            for (int i = 0; i < Count; i++)
            {
                long Offset = Reader.ReadInt64();
                long Length = Reader.ReadInt64();

                // In order, not overlapping, and inside the image
                if ((Offset < End) || (Length <= 0) || (Offset + Length > CompleteSize))
                {
                    throw new BadImageFormatException("Damaged partial FFU");
                }

                Parts.Add((Offset, Length, DataAt));
                DataAt += Length;
                End = Offset + Length;
            }

            if (DataAt != File.Length)
            {
                throw new BadImageFormatException("Damaged partial FFU");
            }

            return Parts;
        }
    }

    // Reads a partial FFU as if it was the complete FFU-image. A read that touches a part that is not there fails.
    // It never hands out made-up data for the missing parts.
    internal sealed class PartialFfuStream : Stream
    {
        private readonly FileStream File;
        private readonly List<(long Offset, long Length, long DataAt)> Parts;
        private readonly long CompleteSize;
        private long CurrentPosition = 0;

        internal PartialFfuStream(string Path)
        {
            File = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                Parts = PartialFfu.ReadIndex(File, out CompleteSize);
            }
            catch
            {
                File.Dispose();
                throw;
            }
        }

        internal bool IsPresent(long Offset, long Count)
        {
            long At = Offset;
            long End = Offset + Count;
            foreach ((long PartOffset, long PartLength, long _) in Parts)
            {
                if ((At >= PartOffset) && (At < PartOffset + PartLength))
                {
                    At = PartOffset + PartLength;
                    if (At >= End)
                    {
                        return true;
                    }
                }
            }

            return Count <= 0;
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => CompleteSize;

        public override long Position
        {
            get
            {
                return CurrentPosition;
            }
            set
            {
                ArgumentOutOfRangeException.ThrowIfNegative(value);
                CurrentPosition = value;
            }
        }

        public override int Read(byte[] Buffer, int Offset, int Count)
        {
            if (CurrentPosition >= CompleteSize)
            {
                return 0;
            }

            int Wanted = (int)Math.Min(Count, CompleteSize - CurrentPosition);
            if (!IsPresent(CurrentPosition, Wanted))
            {
                throw new WPinternalsException(PartialFfu.NotCompleteMessage, PartialFfu.NotCompleteSubMessage);
            }

            int Done = 0;
            while (Done < Wanted)
            {
                (long PartOffset, long PartLength, long DataAt) = Parts.First(p => (CurrentPosition >= p.Offset) && (CurrentPosition < p.Offset + p.Length));
                int Now = (int)Math.Min(Wanted - Done, PartOffset + PartLength - CurrentPosition);
                File.Position = DataAt + (CurrentPosition - PartOffset);
                File.ReadExactly(Buffer, Offset + Done, Now);
                CurrentPosition += Now;
                Done += Now;
            }

            return Done;
        }

        public override long Seek(long Offset, SeekOrigin Origin)
        {
            Position = Origin switch
            {
                SeekOrigin.Begin => Offset,
                SeekOrigin.Current => CurrentPosition + Offset,
                _ => CompleteSize + Offset
            };
            return CurrentPosition;
        }

        public override void Flush()
        {
        }

        public override void SetLength(long Value)
        {
            throw new NotSupportedException();
        }

        public override void Write(byte[] Buffer, int Offset, int Count)
        {
            throw new NotSupportedException();
        }

        protected override void Dispose(bool Disposing)
        {
            if (Disposing)
            {
                File.Dispose();
            }

            base.Dispose(Disposing);
        }
    }
}
