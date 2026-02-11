using System.IO;
using System.Net.Http;

public static class DownloadEngine
{
    private static readonly HttpClient _client = new(new HttpClientHandler { MaxConnectionsPerServer = 100 });

    public static async Task StartDownload(string url, string path, int threads, Action<int> progressCallback)
    {
        using var response = await _client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        long totalSize = response.Content.Headers.ContentLength ?? 0;

        // --- 核心修正：處理小檔案或不支援分段的檔案 ---
        if (totalSize <= 0)
        {
            using var fs = File.Create(path);
            using var stream = await response.Content.ReadAsStreamAsync();
            byte[] buffer = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory())) > 0)
            {
                await fs.WriteAsync(buffer.AsMemory(0, read));
            }
            progressCallback(100); // 下載完畢直接給 100%
            return;
        }

        // --- 多執行緒下載邏輯 ---
        using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Write)) fs.SetLength(totalSize);
        long chunkSize = totalSize / threads;
        long downloaded = 0;

        await Task.WhenAll(Enumerable.Range(0, threads).Select(async i =>
        {
            long start = i * chunkSize;
            long end = (i == threads - 1) ? totalSize - 1 : start + chunkSize - 1;

            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(start, end);
                using var res = await _client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
                using var s = await res.Content.ReadAsStreamAsync();
                using var fileStream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Write, 65536, true);
                fileStream.Seek(start, SeekOrigin.Begin);

                byte[] buffer = new byte[65536];
                int read;
                while ((read = await s.ReadAsync(buffer.AsMemory())) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, read));
                    Interlocked.Add(ref downloaded, read);
                    progressCallback((int)(Interlocked.Read(ref downloaded) * 100 / totalSize));
                }
            }
            catch { /* 建議增加重試機制 */ }
        }));
    }
}