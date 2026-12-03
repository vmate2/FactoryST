using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.IO;
using System.Windows;

namespace FactoryST;

internal static class UpdateChecker
{
    private const string VersionUrl = "https://trefortdok.hu/factoryST/currentVersion";
    private const string DownloadUrl = "https://trefortdok.hu/factoryST/download";
    private static readonly HttpClient HttpClient = new(new HttpClientHandler
    {
        AllowAutoRedirect = false
    })
    {
        Timeout = TimeSpan.FromSeconds(15)
    };

    public static async Task<bool> CheckAndStartInstallerAsync(Action<string> updateStatus)
    {
        string? installerPath = null;
        bool installerStarted = false;

        try
        {
            using var versionResponse = await SendHttpsRequestAsync(VersionUrl, HttpCompletionOption.ResponseContentRead);
            versionResponse.EnsureSuccessStatusCode();

            string versionText = (await versionResponse.Content.ReadAsStringAsync()).Trim();
            if (versionText.StartsWith("v", StringComparison.OrdinalIgnoreCase))
                versionText = versionText.Substring(1);

            if (!Version.TryParse(versionText, out Version? latestVersion))
                throw new InvalidDataException($"The update server returned an invalid version: '{versionText}'.");

            Version currentVersion = NormalizeVersion(Assembly.GetExecutingAssembly().GetName().Version
                ?? throw new InvalidOperationException("The application version could not be determined."));
            latestVersion = NormalizeVersion(latestVersion);

            if (latestVersion <= currentVersion)
                return false;

            MessageBoxResult choice = MessageBox.Show(
                $"FactoryST Studio version {latestVersion} is available. You are using version {currentVersion}.\n\nDownload and install the update now?",
                "FactoryST Studio Update",
                MessageBoxButton.YesNo,
                MessageBoxImage.Information,
                MessageBoxResult.No);

            if (choice != MessageBoxResult.Yes)
                return false;

            updateStatus("Downloading update...");
            installerPath = Path.Combine(Path.GetTempPath(), $"FactoryST-Setup-{Guid.NewGuid():N}.exe");
            using var downloadResponse = await SendHttpsRequestAsync(DownloadUrl, HttpCompletionOption.ResponseHeadersRead);
            downloadResponse.EnsureSuccessStatusCode();

            using var downloadTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            await using (var destination = new FileStream(installerPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await using (var source = await downloadResponse.Content.ReadAsStreamAsync())
                await source.CopyToAsync(destination, downloadTimeout.Token);

            if (!await IsWindowsExecutableAsync(installerPath))
                throw new InvalidDataException("The download did not contain a valid Windows installer.");

            using Process? installerProcess = Process.Start(new ProcessStartInfo(installerPath)
            {
                UseShellExecute = true
            });
            if (installerProcess is null)
                throw new InvalidOperationException("The update installer could not be started.");

            installerStarted = true;
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException
            or TaskCanceledException
            or InvalidDataException
            or IOException
            or UnauthorizedAccessException
            or Win32Exception
            or InvalidOperationException)
        {
            MessageBox.Show(
                $"The update could not be completed. FactoryST Studio will continue starting.\n\n{ex.Message}",
                "FactoryST Studio Update",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return false;
        }
        finally
        {
            if (!installerStarted && installerPath is not null && File.Exists(installerPath))
            {
                try
                {
                    File.Delete(installerPath);
                }
                catch (IOException)
                {
                    // The installer may already be running and holding the downloaded file.
                }
                catch (UnauthorizedAccessException)
                {
                    // A locked temporary installer can be cleaned up by Windows later.
                }
            }
        }
    }

    private static async Task<HttpResponseMessage> SendHttpsRequestAsync(
        string requestUrl,
        HttpCompletionOption completionOption)
    {
        Uri requestUri = new(requestUrl);

        for (int redirectCount = 0; redirectCount <= 5; redirectCount++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
            HttpResponseMessage response = await HttpClient.SendAsync(request, completionOption);

            if (!IsRedirect(response.StatusCode))
                return response;

            Uri? redirectUri = response.Headers.Location is Uri location
                ? (location.IsAbsoluteUri ? location : new Uri(requestUri, location))
                : null;
            response.Dispose();

            if (redirectUri is null || redirectUri.Scheme != Uri.UriSchemeHttps)
                throw new InvalidDataException("The update server returned an unsafe redirect.");

            if (redirectCount == 5)
                throw new InvalidDataException("The update server returned too many redirects.");

            requestUri = redirectUri;
        }

        throw new InvalidOperationException("The update request could not be completed.");
    }

    private static bool IsRedirect(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Redirect
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static Version NormalizeVersion(Version version) =>
        new(version.Major, version.Minor, Math.Max(version.Build, 0), Math.Max(version.Revision, 0));

    private static async Task<bool> IsWindowsExecutableAsync(string path)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length < 2)
            return false;

        byte[] signature = new byte[2];
        int bytesRead = await file.ReadAsync(signature);
        return bytesRead == signature.Length && signature[0] == (byte)'M' && signature[1] == (byte)'Z';
    }
}
