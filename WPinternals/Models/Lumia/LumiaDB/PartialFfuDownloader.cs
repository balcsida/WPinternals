using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using WPinternals.HelperClasses;

namespace WPinternals.Models.Lumia.LumiaDB
{
    // Reads a file on a web server by position, with range requests, and keeps what it fetched in memory.
    internal sealed class RemoteFile : IDisposable
    {
        private const int BlockSize = 1024 * 1024;
        private const int BlocksPerRequest = 8;
        private const int Connections = 4;
        private const int Attempts = 4;
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(120);

        private readonly HttpClient Client = new() { Timeout = Timeout.InfiniteTimeSpan };
        private readonly string Url;
        private readonly Dictionary<long, byte[]> Blocks = [];

        internal long Length { get; }
        internal long BytesFetched;
        internal int Requests;

        internal RemoteFile(string Url)
        {
            this.Url = Url;
            LumiaDbModel.SetUserAgent(Client);

            using CancellationTokenSource Limit = new(RequestTimeout);
            using HttpRequestMessage Request = new(HttpMethod.Head, Url);
            using HttpResponseMessage Response = Client.Send(Request, HttpCompletionOption.ResponseHeadersRead, Limit.Token);
            _ = Response.EnsureSuccessStatusCode();

            if (!Response.Headers.AcceptRanges.Contains("bytes") || Response.Content.Headers.ContentLength is null or 0)
            {
                throw new WPinternalsException("This file cannot be downloaded in part", "The server does not send parts of a file. Download the complete file instead.");
            }

            Length = Response.Content.Headers.ContentLength.Value;
        }

        // Makes sure the ranges are in memory. What is missing is fetched, a few requests at a time.
        // Progress gets the bytes fetched by this call so far, and how many it will fetch.
        internal void Fetch(IEnumerable<(long Offset, long Length)> Ranges, Action<long, long> Progress = null)
        {
            List<long> Missing;
            lock (Blocks)
            {
                Missing = Ranges
                    .Where(r => r.Length > 0)
                    .SelectMany(r => Enumerable.Range(0, (int)(((r.Offset + r.Length - 1) / BlockSize) - (r.Offset / BlockSize) + 1)).Select(i => (r.Offset / BlockSize) + i))
                    .Distinct()
                    .Where(b => !Blocks.ContainsKey(b))
                    .OrderBy(b => b)
                    .ToList();
            }

            // Blocks that follow each other go into one request
            List<(long First, int Count)> Runs = [];
            foreach (long Block in Missing)
            {
                if ((Runs.Count > 0) && (Runs[^1].First + Runs[^1].Count == Block) && (Runs[^1].Count < BlocksPerRequest))
                {
                    Runs[^1] = (Runs[^1].First, Runs[^1].Count + 1);
                }
                else
                {
                    Runs.Add((Block, 1));
                }
            }

            long RunLength((long First, int Count) Run) => Math.Min((long)Run.Count * BlockSize, Length - (Run.First * BlockSize));

            long Total = Runs.Sum(RunLength);
            long Done = 0;

            _ = Parallel.ForEach(Runs, new ParallelOptions { MaxDegreeOfParallelism = Connections }, Run =>
            {
                byte[] Data = Get(Run.First * BlockSize, RunLength(Run), Count => Progress?.Invoke(Interlocked.Add(ref Done, Count), Total));

                lock (Blocks)
                {
                    for (int i = 0; i < Run.Count; i++)
                    {
                        int From = i * BlockSize;
                        Blocks[Run.First + i] = Data[From..Math.Min(From + BlockSize, Data.Length)];
                    }
                }
            });
        }

        // A request that fails or is cut off is repeated for the part that did not arrive.
        private byte[] Get(long Offset, long Count, Action<int> Received)
        {
            byte[] Data = new byte[Count];
            int Have = 0;
            int Failures = 0;

            while (Have < Count)
            {
                try
                {
                    using CancellationTokenSource Limit = new(RequestTimeout);
                    using HttpRequestMessage Request = new(HttpMethod.Get, Url);
                    Request.Headers.Range = new RangeHeaderValue(Offset + Have, Offset + Count - 1);
                    _ = Interlocked.Increment(ref Requests);
                    using HttpResponseMessage Response = Client.Send(Request, HttpCompletionOption.ResponseHeadersRead, Limit.Token);

                    // Anything but exactly the range that was asked for would end up at the wrong place
                    if ((Response.StatusCode != HttpStatusCode.PartialContent) || (Response.Content.Headers.ContentRange?.From != Offset + Have))
                    {
                        throw new IOException("The server did not send the range that was asked for (status " + (int)Response.StatusCode + ").");
                    }

                    using Stream Body = Response.Content.ReadAsStream(Limit.Token);
                    while (Have < Count)
                    {
                        int Read = Body.ReadAsync(Data.AsMemory(Have, (int)Count - Have), Limit.Token).AsTask().GetAwaiter().GetResult();
                        if (Read == 0)
                        {
                            throw new IOException("The connection was closed before the range was complete.");
                        }

                        Have += Read;
                        Failures = 0;
                        _ = Interlocked.Add(ref BytesFetched, Read);
                        Received(Read);
                    }
                }
                catch (Exception) when (++Failures < Attempts)
                {
                    Thread.Sleep(500 * Failures);
                }
            }

            return Data;
        }

        internal byte[] Read(long Offset, long Count)
        {
            if ((Offset < 0) || (Count < 0) || (Offset + Count > Length))
            {
                throw new ArgumentOutOfRangeException(nameof(Offset));
            }

            Fetch([(Offset, Count)]);

            byte[] Result = new byte[Count];
            lock (Blocks)
            {
                long At = Offset;
                while (At < Offset + Count)
                {
                    byte[] Block = Blocks[At / BlockSize];
                    int InBlock = (int)(At % BlockSize);
                    int Now = (int)Math.Min(Block.Length - InBlock, Offset + Count - At);
                    Buffer.BlockCopy(Block, InBlock, Result, (int)(At - Offset), Now);
                    At += Now;
                }
            }

            return Result;
        }

        internal Stream OpenStream()
        {
            return new RemoteFileStream(this);
        }

        public void Dispose()
        {
            Client.Dispose();
        }

        private sealed class RemoteFileStream(RemoteFile Remote) : Stream
        {
            public override bool CanRead => true;
            public override bool CanSeek => true;
            public override bool CanWrite => false;
            public override long Length => Remote.Length;
            public override long Position { get; set; }

            public override int Read(byte[] Buffer, int Offset, int Count)
            {
                int Now = (int)Math.Min(Count, Remote.Length - Position);
                if (Now <= 0)
                {
                    return 0;
                }

                System.Buffer.BlockCopy(Remote.Read(Position, Now), 0, Buffer, Offset, Now);
                Position += Now;
                return Now;
            }

            public override long Seek(long Offset, SeekOrigin Origin)
            {
                Position = Origin switch
                {
                    SeekOrigin.Begin => Offset,
                    SeekOrigin.Current => Position + Offset,
                    _ => Remote.Length + Offset
                };
                return Position;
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
        }
    }

    // Downloads only the parts of an FFU-image that unlocking and Mass Storage mode read, and stores them as a partial FFU.
    internal static class PartialFfuDownloader
    {
        // These two hold the ROM itself and make up nearly all of an FFU-image. Only a full flash or a dump reads them.
        private static readonly string[] LeftOut = ["MainOS", "Data"];

        // The headers are at the start of the image and the partition table is in its last chunks. Fetching both right away saves round trips.
        private const long HeadSize = 4 * 1024 * 1024;
        private const long TailSize = 1024 * 1024;

        // What is left without the ROM is 20 to 30 MB for the images that were looked at. Much more than that means the image is laid out differently.
        private const long MaxSize = 400L * 1024 * 1024;

        internal static string GetTargetPath(string Url, string Folder)
        {
            return Path.Combine(Folder, Path.GetFileNameWithoutExtension(DownloadsViewModel.GetFileNameFromURL(Url)) + PartialFfu.Extension);
        }

        // Returns the path of the partial FFU. Blocks until it is there, so call this on a worker thread.
        // Progress gets the bytes that were fetched so far and the total.
        internal static string Download(string Url, string Folder, Action<long, long> Progress = null)
        {
            string Target = GetTargetPath(Url, Folder);
            if (File.Exists(Target) && IsUsable(Target))
            {
                return Target;
            }

            using RemoteFile Remote = new(Url);
            Remote.Fetch([(0, Math.Min(HeadSize, Remote.Length)), (Math.Max(0, Remote.Length - TailSize), Math.Min(TailSize, Remote.Length))]);

            // The image is read where it is. Only what is read gets fetched.
            FFU Image = new(Url, Remote.OpenStream);
            List<(long Offset, long Length)> Extents = Image.GetFileExtents(p => !LeftOut.Contains(p.Name, StringComparer.OrdinalIgnoreCase));

            long Total = Extents.Sum(e => e.Length);
            if (Total > MaxSize)
            {
                throw new WPinternalsException("This FFU-image cannot be downloaded in part", "Without the ROM there are still " + (Total / 1024 / 1024) + " MB left, which is more than expected. Download the complete FFU-image instead.");
            }

            Remote.Fetch(Extents, (Done, Missing) => Progress?.Invoke(Total - Missing + Done, Total));

            // The security header has a hash for every chunk that comes after it, so everything that is kept can be checked.
            List<(long Offset, byte[] Data)> Parts = [];
            foreach ((long Offset, long Length) in Extents)
            {
                byte[] Data = Remote.Read(Offset, Length);
                long HashedFrom = Math.Max(Offset, Image.SecurityHeader.Length);
                if ((HashedFrom < Offset + Length) && !Image.VerifyChunks(HashedFrom, HashedFrom == Offset ? Data : Data[(int)(HashedFrom - Offset)..]))
                {
                    throw new WPinternalsException("The download is damaged", "What arrived of \"" + DownloadsViewModel.GetFileNameFromURL(Url) + "\" does not match the checksums in the FFU-image. Try again.");
                }

                Parts.Add((Offset, Data));
            }

            _ = Directory.CreateDirectory(Folder);
            string Temp = Target + ".tmp";
            PartialFfu.Write(Temp, Remote.Length, Parts);
            File.Move(Temp, Target, true);

            LogFile.Log("Downloaded " + (Total / 1024 / 1024) + " MB of " + (Remote.Length / 1024 / 1024) + " MB in " + Remote.Requests + " requests: " + Target, LogType.FileOnly);

            return Target;
        }

        private static bool IsUsable(string Path)
        {
            try
            {
                return new FFU(Path).IsPartial;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
