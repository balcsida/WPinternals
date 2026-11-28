/*
 * Copyright (c) Gustave Monce and Contributors
 * Copyright (c) ADeltaX and Contributors
 * 
 * Permission is hereby granted, free of charge, to any person obtaining a copy
 * of this software and associated documentation files (the "Software"), to deal
 * in the Software without restriction, including without limitation the rights
 * to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
 * copies of the Software, and to permit persons to whom the Software is
 * furnished to do so, subject to the following conditions:
 * 
 * The above copyright notice and this permission notice shall be included in all
 * copies or substantial portions of the Software.
 * 
 * THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
 * IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
 * FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
 * AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
 * LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
 * OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
 * SOFTWARE.
 */
using Microsoft.Win32.SafeHandles;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace WPinternals
{
    public class GeneralDownloadProgress
    {
        public long EstimatedTotalBytes;
        public long DownloadedTotalBytes;
        public int NumFilesDownloadedSuccessfully;
        public int NumFilesDownloadedUnsuccessfully;
        public int NumFiles;

        public FileDownloadStatus[] DownloadedStatus;
    }

    public enum FileStatus
    {
        Downloading,
        Verifying,
        Completed,
        Expired,
        Failed
    }

    public class FileDownloadStatus
    {
        public FileStatus FileStatus;
        public long DownloadedBytes;
        public long HashedBytes;
        public FileDownloadInformation File;
        public FileDownloadStatus(FileDownloadInformation file)
        {
            File = file;
        }
    }

    public class FileDownloadInformation
    {
        public string DownloadUrl
        {
            get; set;
        }
        public string FileName
        {
            get; set;
        }
        public long FileSize
        {
            get; set;
        }
        public string Hash
        {
            get; set;
        }
        public string HashAlgorithm
        {
            get; set;
        }

        public FileDownloadInformation(string DownloadUrl, string FileName, long FileSize, string Hash, string HashAlgorithm)
        {
            this.DownloadUrl = DownloadUrl;
            this.FileName = FileName;
            this.FileSize = FileSize;
            this.Hash = Hash;
            this.HashAlgorithm = HashAlgorithm;
        }
    }

    public class HttpDownloader : IDisposable
    {
        private const long SEGMENT_SIZE = 33_554_432; //A file is fetched in segments of 32MB
        private const int CONNECTIONS_PER_FILE = 4; //Segments that are fetched at the same time
        private const int SEGMENT_RETRIES = 5;
        private const int RETRY_DELAY_MS = 500;
        private const int PROGRESS_INTERVAL_MS = 200;
        private static readonly TimeSpan STALL_TIMEOUT = TimeSpan.FromSeconds(30);
        private const string TEMP_DOWNLOAD_EXTENSION = ".dlTmp";
        private const string PART_DOWNLOAD_EXTENSION = ".dlPart";
        private const string MAP_EXTENSION = ".map";

        private readonly HttpClient _hc;
        public string DownloadFolderPath
        {
            get; set;
        }
        public int DownloadThreads
        {
            get; set;
        }
        public int DownloadRetries
        {
            get; set;
        }
        public bool VerifyFiles
        {
            get; set;
        }

        public HttpDownloader(string downloadFolderPath, int downloadThreads = 4, bool verifyFiles = true, IWebProxy proxy = null, bool useSystemProxy = true)
        {
            HttpClientHandler filter = new()
            {
                AutomaticDecompression = DecompressionMethods.All,
                MaxConnectionsPerServer = 512,
            };

            if (proxy != null || !useSystemProxy)
            {
                filter.Proxy = proxy;
            }

            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                filter.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator; //For Linux, MS cert isn't trusted lol ¯\_(ツ)_/¯
            }

            _hc = new HttpClient(filter)
            {
                Timeout = TimeSpan.FromSeconds(10)
            };
            _hc.DefaultRequestHeaders.Connection.Add("keep-alive");
            WPinternals.Models.Lumia.LumiaDB.LumiaDbModel.SetUserAgent(_hc);

            DownloadThreads = downloadThreads;
            DownloadFolderPath = downloadFolderPath;
            VerifyFiles = verifyFiles;
        }

        public async Task<bool> DownloadAsync(List<FileDownloadInformation> Files, IProgress<GeneralDownloadProgress> generalDownloadProgress, CancellationToken cancellationToken = default)
        {
            return await ParallelQueue(Files, DownloadFile, generalDownloadProgress, DownloadThreads, cancellationToken);
        }

        public async Task<bool> DownloadAsync(FileDownloadInformation File, IProgress<FileDownloadStatus> downloadProgress = null, CancellationToken cancellationToken = default)
        {
            return await DownloadFile(File, downloadProgress, cancellationToken);
        }

        private static async ValueTask<bool> ParallelQueue(List<FileDownloadInformation> items, Func<FileDownloadInformation, IProgress<FileDownloadStatus>, CancellationToken, ValueTask<bool>> func,
            IProgress<GeneralDownloadProgress> generalProgress, int threads, CancellationToken cancellationToken)
        {
            Queue<FileDownloadInformation> pending = new(items);
            Task<bool>[] workingSlots = new Task<bool>[threads];
            int workingThreadsCount = 0;

            GeneralDownloadProgress generalDownloadProgress = new()
            {
                DownloadedStatus = new FileDownloadStatus[threads],
                NumFiles = items.Count
            };

            bool result = true;
            while (pending.Count + workingThreadsCount != 0)
            {
                if (workingThreadsCount < threads && pending.Count != 0)
                {
                    FileDownloadInformation item = pending.Dequeue();
                    FileDownloadStatus fileStatus = new(item);
                    Progress<FileDownloadStatus> progress = new();

                    workingThreadsCount++;
                    GetFreeSlotIndex(workingSlots, out int freeSlotIndex);
                    generalDownloadProgress.DownloadedStatus[freeSlotIndex] = fileStatus;

                    progress.ProgressChanged += (s, e) =>
                    {
                        generalDownloadProgress.DownloadedTotalBytes += e.DownloadedBytes - generalDownloadProgress.DownloadedStatus[freeSlotIndex].DownloadedBytes;
                        generalDownloadProgress.DownloadedStatus[freeSlotIndex].DownloadedBytes = e.DownloadedBytes;
                        generalDownloadProgress.DownloadedStatus[freeSlotIndex].HashedBytes = e.HashedBytes;
                        generalDownloadProgress.DownloadedStatus[freeSlotIndex].FileStatus = e.FileStatus;
                        generalProgress?.Report(generalDownloadProgress);
                    };

                    workingSlots[freeSlotIndex] = Task.Run(async () => await func(item, progress, cancellationToken));
                }
                else
                {
                    _ = await Task.WhenAny(workingSlots.Where(t => t != null));

                    for (int i = 0; i < workingSlots.Length; i++)
                    {
                        if (workingSlots[i]?.IsCompleted == true)
                        {
                            if (workingSlots[i].Result)
                            {
                                generalDownloadProgress.NumFilesDownloadedSuccessfully++;
                            }
                            else
                            {
                                generalDownloadProgress.NumFilesDownloadedUnsuccessfully++;
                                result = false;
                            }

                            workingThreadsCount--;
                            workingSlots[i].Dispose();
                            workingSlots[i] = null;
                        }
                    }
                }

                cancellationToken.ThrowIfCancellationRequested();
            }

            return result;
        }

        private async ValueTask<bool> DownloadFile(FileDownloadInformation downloadFile, IProgress<FileDownloadStatus> progress, CancellationToken cancellationToken)
        {
            return await HttpDownload(DownloadFolderPath, downloadFile, _hc, VerifyFiles, progress, cancellationToken: cancellationToken);
        }

        private static async ValueTask<bool> HttpDownload(string basePath, FileDownloadInformation downloadFile, HttpClient httpClient, bool verifyFiles,
            IProgress<FileDownloadStatus> downloadProgress = null, int bufferSize = 65_536, CancellationToken cancellationToken = default)
        {
            long totalBytesRead = 0;
            long hashedBytes = 0;

            try
            {
                //This path will be used for downloaded and validated files, moved/renamed
                string filePath = Path.Combine(basePath, downloadFile.FileName);

                //A download in one piece, written front to back. Its length is how far it got.
                string tempFilePath = filePath + TEMP_DOWNLOAD_EXTENSION;

                //A download in segments. The file has its full size from the start, and the map next to it lists the segments that are complete.
                string partFilePath = filePath + PART_DOWNLOAD_EXTENSION;
                string mapFilePath = partFilePath + MAP_EXTENSION;

                //If we have an already completed file, prefer this under certain conditions.
                if (File.Exists(tempFilePath) && File.Exists(filePath))
                {
                    FileInfo tmpFileInfo = new(tempFilePath);
                    FileInfo fileInfo = new(filePath);
                    if (tmpFileInfo.Length == downloadFile.FileSize)
                    {
                        File.Delete(filePath);
                    }
                    else if (fileInfo.Length == downloadFile.FileSize)
                    {
                        File.Delete(tempFilePath);
                    }
                    else
                    {
                        File.Delete(filePath);
                    }
                }

                if (File.Exists(tempFilePath))
                {
                    FileInfo tmpFileInfo = new(tempFilePath);

                    if (tmpFileInfo.Length == downloadFile.FileSize)
                    {
                        //Decrypted file should match estimated bytes.
                        //Imagine if it crashed during hashing, the file may be valid.
                        //So... lets rename this file so it can be verified.
                        File.Move(tempFilePath, filePath);
                        totalBytesRead = tmpFileInfo.Length;
                    }
                    else if (tmpFileInfo.Length > downloadFile.FileSize)
                    {
                        //If it's bigger then we have a problem.
                        //Just... delete the file.
                        File.Delete(tempFilePath);
                    }

                    //A shorter file is the start of the download. The segmented download below takes it over.
                }

                if (File.Exists(filePath))
                {
                    //If the filename was renamed then the download must have been completed successfully,
                    //we just hash to be sure that the file hasn't been tampered
                    if (verifyFiles)
                    {
                        FileStream fileStreamToHash = File.Open(filePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
                        totalBytesRead = fileStreamToHash.Length;
                        bool hashResult = await HashWithProgress(fileStreamToHash);
                        fileStreamToHash.Dispose();

                        if (hashResult)
                        {
                            //Nice, the file is ok, return success.
                            return true;
                        }
                        else
                        {
                            //The file is not ok.
                            //It's better to delete this file and redownload from scratch
                            //instead of partially downloading the missing parts and found later that the entire file was corrupted.
                            File.Delete(filePath);

                            totalBytesRead = 0;
                            hashedBytes = 0;
                        }
                    }
                    else
                    {
                        //At your own risk lol
                        FileInfo fileInfo = new(filePath);
                        downloadProgress?.Report(new FileDownloadStatus(downloadFile)
                        {
                            DownloadedBytes = fileInfo.Length,
                            FileStatus = FileStatus.Completed
                        });
                        return true;
                    }
                }

                //Before we need to create a directory.
                _ = Directory.CreateDirectory(Path.GetDirectoryName(filePath));

                using HttpRequestMessage httpRequestMessageHead = new(HttpMethod.Head, new Uri(downloadFile.DownloadUrl));
                using HttpResponseMessage response = await httpClient.SendAsync(httpRequestMessageHead, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

                //Technically the  server reports both content-length and Accept-Ranges.
                long? contentLength = response.Content.Headers.ContentLength;
                bool hasAcceptRanges = response.Headers.AcceptRanges.Contains("bytes");

                //This is just a fallback in case the file delivery server goes nuts.
                if (!hasAcceptRanges || contentLength is null or 0)
                {
                    //We don't have a way to download from a specific range, hence we download everything from scratch... Sadly.
                    using FileStream streamToWriteTo = File.Open(tempFilePath, FileMode.Create, FileAccess.ReadWrite, FileShare.Read);

                    downloadProgress?.Report(new FileDownloadStatus(downloadFile)
                    {
                        DownloadedBytes = 0,
                        FileStatus = FileStatus.Downloading
                    });

                    //TODO: add download reporting for this
                    //TODO: may throw an exception if the server suddently closes the connection (e.g. file expired.)

                    using HttpResponseMessage fullFileResp = await httpClient.GetAsync(downloadFile.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                    _ = fullFileResp.EnsureSuccessStatusCode();
                    using Stream streamToReadFrom = await fullFileResp.Content.ReadAsStreamAsync(cancellationToken);

                    await streamToReadFrom.CopyToAsync(streamToWriteTo, cancellationToken);
                    totalBytesRead = streamToWriteTo.Length;

                    downloadProgress?.Report(new FileDownloadStatus(downloadFile)
                    {
                        DownloadedBytes = totalBytesRead,
                        FileStatus = FileStatus.Downloading
                    });

                    if (verifyFiles)
                    {
                        _ = streamToWriteTo.Seek(0, SeekOrigin.Begin);
                        bool hashResult = await HashWithProgress(streamToWriteTo);

                        if (hashResult)
                        {
                            streamToWriteTo.Close();
                            File.Move(tempFilePath, filePath);
                        }

                        return hashResult;
                    }
                    else
                    {
                        streamToWriteTo.Close();
                        File.Move(tempFilePath, filePath);

                        downloadProgress?.Report(new FileDownloadStatus(downloadFile)
                        {
                            DownloadedBytes = totalBytesRead,
                            FileStatus = FileStatus.Completed
                        });

                        return true;
                    }
                }

                FileStatus status = await DownloadSegments(downloadFile.DownloadUrl, partFilePath, mapFilePath, tempFilePath, contentLength.Value, httpClient, bufferSize,
                    bytes =>
                    {
                        totalBytesRead = bytes;
                        downloadProgress?.Report(new FileDownloadStatus(downloadFile)
                        {
                            DownloadedBytes = bytes,
                            FileStatus = FileStatus.Downloading
                        });
                    }, cancellationToken);

                if (status != FileStatus.Completed)
                {
                    //The part file and its map stay, so that the next attempt only fetches what is missing.
                    downloadProgress?.Report(new FileDownloadStatus(downloadFile)
                    {
                        DownloadedBytes = totalBytesRead,
                        FileStatus = status
                    });

                    return false;
                }

                totalBytesRead = contentLength.Value;

                if (verifyFiles)
                {
                    bool hashResult;
                    using (FileStream streamToHash = File.Open(partFilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        hashResult = await HashWithProgress(streamToHash);
                    }

                    if (hashResult)
                    {
                        File.Move(partFilePath, filePath);
                    }
                    else
                    {
                        File.Delete(partFilePath);
                    }

                    return hashResult;
                }
                else
                {
                    File.Move(partFilePath, filePath);

                    downloadProgress?.Report(new FileDownloadStatus(downloadFile)
                    {
                        DownloadedBytes = totalBytesRead,
                        FileStatus = FileStatus.Completed
                    });

                    return true;
                }
            }
            catch //(Exception ex)
            {
                downloadProgress?.Report(new FileDownloadStatus(downloadFile)
                {
                    DownloadedBytes = totalBytesRead,
                    FileStatus = FileStatus.Failed
                });

                return false;
            }

            //C# 7 - Local Functions
            async ValueTask<bool> HashWithProgress(Stream strm)
            {
                Progress<long> progressHashedBytes = new();
                progressHashedBytes.ProgressChanged += (s, e) =>
                {
                    hashedBytes = e;
                    downloadProgress?.Report(new FileDownloadStatus(downloadFile)
                    {
                        DownloadedBytes = totalBytesRead,
                        HashedBytes = hashedBytes,
                        FileStatus = FileStatus.Verifying
                    });
                };

                bool hashMatches = true;
                switch (downloadFile.HashAlgorithm?.ToLower())
                {
                    case "sha1":
                        hashMatches = await IsDownloadedFileValidSHA1(strm, downloadFile.Hash,
                                                        progressHashedBytes, cancellationToken);
                        break;
                    case "sha256":
                        hashMatches = await IsDownloadedFileValidSHA256(strm, downloadFile.Hash,
                                                        progressHashedBytes, cancellationToken);
                        break;
                }

                if (hashMatches)
                {
                    downloadProgress?.Report(new FileDownloadStatus(downloadFile)
                    {
                        DownloadedBytes = totalBytesRead,
                        HashedBytes = hashedBytes,
                        FileStatus = FileStatus.Completed
                    });
                    return true;
                }
                else
                {
                    downloadProgress?.Report(new FileDownloadStatus(downloadFile)
                    {
                        DownloadedBytes = totalBytesRead,
                        HashedBytes = hashedBytes,
                        FileStatus = FileStatus.Failed
                    });
                    return false;
                }
            }
        }

        // Downloads the file in segments, a few at a time, and writes each segment at its place in the part file.
        // One connection after the other is much slower than what the server and the line can do.
        // Returns Completed, Expired (the server does not have the file) or Failed.
        private static async Task<FileStatus> DownloadSegments(string url, string partFilePath, string mapFilePath, string frontToBackFilePath, long size,
            HttpClient httpClient, int bufferSize, Action<long> reportProgress, CancellationToken cancellationToken)
        {
            int segmentCount = (int)((size + SEGMENT_SIZE - 1) / SEGMENT_SIZE);
            long SegmentStart(int index) => index * SEGMENT_SIZE;
            long SegmentEnd(int index) => Math.Min(SegmentStart(index) + SEGMENT_SIZE, size); // exclusive

            // A download that was written front to back (older versions did that) has everything up to its length.
            if (!File.Exists(partFilePath) && File.Exists(frontToBackFilePath))
            {
                long have = Math.Min(new FileInfo(frontToBackFilePath).Length, size);
                File.Move(frontToBackFilePath, partFilePath);
                WriteMap(mapFilePath, size, Enumerable.Range(0, (int)(have / SEGMENT_SIZE)));
            }

            bool[] done = File.Exists(partFilePath) ? ReadMap(mapFilePath, size, segmentCount) : null;
            if (done == null)
            {
                done = new bool[segmentCount];
                WriteMap(mapFilePath, size, []);
            }

            long received = 0;
            for (int i = 0; i < segmentCount; i++)
            {
                if (done[i])
                {
                    received += SegmentEnd(i) - SegmentStart(i);
                }
            }

            ConcurrentQueue<int> pending = new(Enumerable.Range(0, segmentCount).Where(i => !done[i]));
            FileStatus result = FileStatus.Completed;
            object sync = new();
            Stopwatch clock = Stopwatch.StartNew();
            long lastReport = -PROGRESS_INTERVAL_MS;

            using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            using (SafeFileHandle handle = File.OpenHandle(partFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read))
            {
                // Sparse, so that a segment further on can be written without Windows first filling everything before it with zeros.
                SetSparse(handle, true);
                RandomAccess.SetLength(handle, size);
                reportProgress(received);

                void Fail(FileStatus status)
                {
                    lock (sync)
                    {
                        if (result == FileStatus.Completed)
                        {
                            result = status;
                        }
                    }

                    stop.Cancel();
                }

                void Add(int count)
                {
                    long total = Interlocked.Add(ref received, count);
                    long now = clock.ElapsedMilliseconds;
                    long previous = Interlocked.Read(ref lastReport);
                    if ((now - previous >= PROGRESS_INTERVAL_MS) && (Interlocked.CompareExchange(ref lastReport, now, previous) == previous))
                    {
                        reportProgress(total);
                    }
                }

                async Task Worker()
                {
                    byte[] buffer = new byte[bufferSize];

                    while (!stop.IsCancellationRequested && pending.TryDequeue(out int index))
                    {
                        long last = SegmentEnd(index) - 1;
                        long position = SegmentStart(index); // What arrived stays when a request is repeated
                        int failures = 0;

                        while (position <= last)
                        {
                            try
                            {
                                // Gives up on a connection that stops sending
                                using CancellationTokenSource stall = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                                stall.CancelAfter(STALL_TIMEOUT);

                                using HttpRequestMessage request = CreateRequestHeaderForRange(HttpMethod.Get, url, position, last);
                                using HttpResponseMessage part = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token);

                                if (part.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Unauthorized)
                                {
                                    Fail(FileStatus.Expired);
                                    return;
                                }

                                // Anything but exactly the range that was asked for would end up at the wrong place in the file
                                System.Net.Http.Headers.ContentRangeHeaderValue range = part.Content.Headers.ContentRange;
                                if ((part.StatusCode != HttpStatusCode.PartialContent) || (range?.From != position) || ((range.Length != null) && (range.Length != size)))
                                {
                                    throw new IOException("The server did not send the range that was asked for.");
                                }

                                using Stream stream = await part.Content.ReadAsStreamAsync(stall.Token);
                                while (position <= last)
                                {
                                    stall.CancelAfter(STALL_TIMEOUT);
                                    int read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, last - position + 1)), stall.Token);
                                    if (read == 0)
                                    {
                                        throw new IOException("The connection was closed before the range was complete.");
                                    }

                                    RandomAccess.Write(handle, buffer.AsSpan(0, read), position);
                                    position += read;
                                    failures = 0;
                                    Add(read);
                                }
                            }
                            catch (Exception)
                            {
                                if (stop.IsCancellationRequested)
                                {
                                    return;
                                }

                                if (++failures > SEGMENT_RETRIES)
                                {
                                    Fail(FileStatus.Failed);
                                    return;
                                }

                                try
                                {
                                    await Task.Delay(RETRY_DELAY_MS * failures, stop.Token);
                                }
                                catch (OperationCanceledException)
                                {
                                    return;
                                }
                            }
                        }

                        // The data goes to disk before the map says so. After a power cut the map must not claim more than the file has.
                        RandomAccess.FlushToDisk(handle);
                        lock (sync)
                        {
                            done[index] = true;
                            File.AppendAllText(mapFilePath, MapEntry(index));
                        }
                    }
                }

                await Task.WhenAll(Enumerable.Range(0, Math.Min(CONNECTIONS_PER_FILE, pending.Count)).Select(_ => Task.Run(Worker)));

                if ((result == FileStatus.Completed) && done.All(d => d))
                {
                    RandomAccess.FlushToDisk(handle);
                    SetSparse(handle, false);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (result != FileStatus.Completed)
            {
                return result;
            }

            if (!done.All(d => d))
            {
                return FileStatus.Failed;
            }

            File.Delete(mapFilePath);
            reportProgress(size);
            return FileStatus.Completed;
        }

        // The map is a line with the file size and the segment size, and then a line for every segment that is complete.
        private static string MapHeader(long size)
        {
            return "segments " + size.ToString(CultureInfo.InvariantCulture) + " " + SEGMENT_SIZE.ToString(CultureInfo.InvariantCulture) + ";";
        }

        private static string MapEntry(int index)
        {
            return index.ToString(CultureInfo.InvariantCulture) + ";\n";
        }

        private static void WriteMap(string mapFilePath, long size, IEnumerable<int> finished)
        {
            File.WriteAllText(mapFilePath, MapHeader(size) + "\n" + string.Concat(finished.Select(MapEntry)));
        }

        // Returns null when there is no map for a file of this size, which means nothing of the part file can be trusted.
        private static bool[] ReadMap(string mapFilePath, long size, int segmentCount)
        {
            if (!File.Exists(mapFilePath))
            {
                return null;
            }

            string[] lines = File.ReadAllText(mapFilePath).Split('\n');
            if (lines[0].Trim() != MapHeader(size))
            {
                return null;
            }

            bool[] done = new bool[segmentCount];
            foreach (string line in lines.Skip(1))
            {
                // A line without its semicolon was cut off while it was written
                string entry = line.Trim();
                if (entry.EndsWith(';') && int.TryParse(entry[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out int index) && (index >= 0) && (index < segmentCount))
                {
                    done[index] = true;
                }
            }

            return done;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(SafeFileHandle hDevice, uint dwIoControlCode, ref byte lpInBuffer, int nInBufferSize, IntPtr lpOutBuffer, int nOutBufferSize, out int lpBytesReturned, IntPtr lpOverlapped);

        private static void SetSparse(SafeFileHandle handle, bool sparse)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                return;
            }

            try
            {
                byte flag = (byte)(sparse ? 1 : 0);
                _ = DeviceIoControl(handle, 0x000900C4, ref flag, 1, IntPtr.Zero, 0, out _, IntPtr.Zero); // FSCTL_SET_SPARSE
            }
            catch (Exception)
            {
                // Not every file system has sparse files. The download works without.
            }
        }

        #region Helpers

        private static async ValueTask<bool> IsDownloadedFileValidSHA256(Stream fileStream, string base64Hash, IProgress<long> progress = null, CancellationToken cancellationToken = default)
        {
            using SHA256 hashAlgo = SHA256.Create();
            byte[] hashByte = await ComputeHashAsyncT(hashAlgo, fileStream, progress, cancellationToken: cancellationToken);
            return ByteArraySpanCompare(Convert.FromBase64String(base64Hash), hashByte);
        }

        private static async ValueTask<bool> IsDownloadedFileValidSHA1(Stream fileStream, string base64Hash, IProgress<long> progress = null, CancellationToken cancellationToken = default)
        {
            using SHA1 hashAlgo = SHA1.Create();
            byte[] hashByte = await ComputeHashAsyncT(hashAlgo, fileStream, progress, cancellationToken: cancellationToken);
            return ByteArraySpanCompare(Convert.FromBase64String(base64Hash), hashByte);
        }

        public static async ValueTask<byte[]> ComputeHashAsyncT(HashAlgorithm hashAlgorithm, Stream fileStream, IProgress<long> progress = null,
                    int bufferSize = 1_048_576, CancellationToken cancellationToken = default)
        {
            int readBytes;
            long totalBytesRead = 0;
            long bufSizeEffective = Math.Min(bufferSize, fileStream.Length);
            byte[] buffer = new byte[bufSizeEffective];
            using MemoryStream ms = new(buffer);
            using CryptoStream cs = new(ms, hashAlgorithm, CryptoStreamMode.Write);
            while ((readBytes = await fileStream.ReadAsync(buffer, cancellationToken)) > 0)
            {
                await cs.WriteAsync(buffer.AsMemory(0, readBytes), cancellationToken);
                ms.Position = 0;
                totalBytesRead += readBytes;
                progress?.Report(totalBytesRead);
                cancellationToken.ThrowIfCancellationRequested();
            }
            cs.FlushFinalBlock();
            return hashAlgorithm.Hash;
        }

        private static bool ByteArraySpanCompare(ReadOnlySpan<byte> a1, ReadOnlySpan<byte> a2)
        {
            return a1.SequenceEqual(a2);
        }

        private static void GetFreeSlotIndex<T>(T[] array, out int firstFreeTaskIndex)
        {
            firstFreeTaskIndex = -1;
            for (int i = 0; i < array.Length; i++)
            {
                if (array[i] == null)
                {
                    firstFreeTaskIndex = i;
                    break;
                }
            }
        }

        private static HttpRequestMessage CreateRequestHeaderForRange(HttpMethod method, string url, long from, long to)
        {
            HttpRequestMessage request = new(method, new Uri(url));
            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(from, to);
            return request;
        }

        #endregion

        public void Dispose()
        {
            //Release all resources that have been instanced and used
            _hc.Dispose();
            GC.SuppressFinalize(this);
        }
    }
}