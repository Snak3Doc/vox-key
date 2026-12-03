using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using VoxKey.Core.Logging;

namespace VoxKey.Core.Downloads;

/// <summary>
/// Downloads one pinned file: resumable, checksum-verified, and only moved into place once it
/// matches. Shared by the model downloader and the CUDA runtime downloader so there is a
/// single implementation of "fetch this exact file, or fail loudly".
/// </summary>
public sealed class FileDownloader(HttpClient http, IAppLog log)
{
    internal const int BufferSize = 1 << 20; // 1 MiB

    /// <summary>
    /// Fetches <paramref name="url"/> to <paramref name="finalPath"/>, resuming any partial
    /// download beside it. Throws <see cref="ModelDownloadException"/> on anything the user
    /// could retry; the partial file is kept unless the content was wrong.
    /// </summary>
    public async Task DownloadAsync(
        string url,
        string finalPath,
        long expectedBytes,
        string expectedSha256,
        string describeAs,
        IProgress<DownloadProgress>? progress,
        string progressGroup,
        CancellationToken cancellationToken)
    {
        var partialPath = finalPath + ".partial";
        var directory = Path.GetDirectoryName(finalPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var existing = File.Exists(partialPath) ? new FileInfo(partialPath).Length : 0;
        if (existing > expectedBytes)
        {
            // A stale or corrupt partial; start again rather than guess.
            log.Warn($"Discarding an oversized partial download of {describeAs}.");
            File.Delete(partialPath);
            existing = 0;
        }

        if (existing < expectedBytes)
        {
            existing = await FetchAsync(url, partialPath, existing, expectedBytes, describeAs,
                progressGroup, progress, cancellationToken).ConfigureAwait(false);
        }

        if (existing != expectedBytes)
        {
            throw new ModelDownloadException(
                $"{describeAs} downloaded as {existing:N0} bytes but should be {expectedBytes:N0}.");
        }

        progress?.Report(new DownloadProgress(progressGroup, describeAs, existing, expectedBytes));

        var actual = await ComputeSha256Async(partialPath, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(partialPath);
            throw new ModelDownloadException(
                $"{describeAs} failed its checksum. The download was discarded; try again.");
        }

        File.Move(partialPath, finalPath, overwrite: true);
        log.Info($"Downloaded and verified {describeAs} ({expectedBytes:N0} bytes).");
    }

    private async Task<long> FetchAsync(
        string url,
        string partialPath,
        long resumeFrom,
        long expectedBytes,
        string describeAs,
        string progressGroup,
        IProgress<DownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (resumeFrom > 0)
        {
            request.Headers.Range = new RangeHeaderValue(resumeFrom, null);
            log.Info($"Resuming {describeAs} from {resumeFrom:N0} bytes.");
        }

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new ModelDownloadException($"Could not reach the download server for {describeAs}.", ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ModelDownloadException($"The download of {describeAs} timed out.", ex);
        }

        using (response)
        {
            if (resumeFrom > 0 && response.StatusCode != HttpStatusCode.PartialContent)
            {
                // The server ignored our Range header, so the body starts from zero again.
                log.Info($"{describeAs}: the server does not support resuming; starting over.");
                resumeFrom = 0;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new ModelDownloadException(
                    $"The server returned {(int)response.StatusCode} for {describeAs}.");
            }

            var mode = resumeFrom > 0 ? FileMode.Append : FileMode.Create;
            await using var output = new FileStream(partialPath, mode, FileAccess.Write, FileShare.None, BufferSize);
            await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);

            var buffer = new byte[BufferSize];
            var received = resumeFrom;
            var lastReport = DateTime.UtcNow;

            while (true)
            {
                var read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                received += read;

                // Throttled so a multi-gigabyte download does not flood the UI thread.
                if ((DateTime.UtcNow - lastReport).TotalMilliseconds >= 100)
                {
                    lastReport = DateTime.UtcNow;
                    progress?.Report(new DownloadProgress(progressGroup, describeAs, received, expectedBytes));
                }
            }

            return received;
        }
    }

    internal static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }
}
