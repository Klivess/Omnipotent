using FFMpegCore;
using Omnipotent.Data_Handling;
using Omnipotent.Services.MemeScraper;
using System.Drawing;
using System.Text;

namespace Omnipotent.Services.OmniTube.Video_Factory
{
    public class VideoFactory
    {
        OmniTube parent;
        public VideoFactory(OmniTube parent)
        {
            this.parent = parent;
        }

        public async Task EnsureFFmpegInstalledAsync()
        {
            using var http = new HttpClient();
            foreach (var tool in new[] { FFmpegInstaller.FFmpeg, FFmpegInstaller.FFprobe })
            {
                try
                {
                    // HttpClient's own timeout ends with the headers; this one covers the ~55 MB body too.
                    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(15));
                    bool installed = await FFmpegInstaller.InstallIfMissingAsync(http, OmniPaths.GetPath(OmniPaths.GlobalPaths.FFMpegDirectory), tool, timeout.Token);
                    parent.ServiceLog(installed ? $"{tool.ExeName} was missing and has been installed." : $"{tool.ExeName} is already installed.");
                }
                catch (Exception ex)
                {
                    // Called from an async void ServiceMain, where an escaping exception would end the process.
                    parent.ServiceLogError(ex, $"Could not install {tool.ExeName}; video and thumbnail work stays unavailable until it is installed.");
                }
            }

            GlobalFFOptions.Configure(new FFOptions
            {
                BinaryFolder = OmniPaths.GetPath(OmniPaths.GlobalPaths.FFMpegDirectory),
                WorkingDirectory = OmniPaths.GetPath(OmniPaths.GlobalPaths.FFMpegWorkingDirectory),
            });
        }

        public async Task<bool> ProduceMemeCompilation(List<InstagramScrapeUtilities.InstagramReel> reels, string videoOutputPath = "")
        {
            parent.ServiceLog("Starting meme compilation video production...");
            string tempDir = Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.FFMpegWorkingDirectory), "OmniTubeMemeCompilation_" + Guid.NewGuid());
            Directory.CreateDirectory(tempDir);

            var standardWidth = 1080;
            var standardHeight = 1920;
            var standardFramerate = 30;
            var standardFormat = "mp4";
            var standardCodec = "libx264";
            var standardAudioCodec = "aac";
            var convertedFiles = new List<string>();

            try
            {
                foreach (var reel in reels)
                {
                    string inputPath = reel.GetInstagramReelVideoFilePath();
                    string outputPath = Path.Combine(tempDir, $"{Path.GetFileNameWithoutExtension(inputPath)}_converted.{standardFormat}");

                    var conversion = await FFMpegArguments
                        .FromFileInput(inputPath)
                        .OutputToFile(outputPath, true, options => options
                            .WithVideoCodec(standardCodec)
                            .WithAudioCodec(standardAudioCodec)
                            .WithCustomArgument($"-vf scale={standardWidth}:{standardHeight}")
                            .WithCustomArgument($"-r {standardFramerate}")
                            .WithCustomArgument("-preset veryfast")
                            .ForceFormat(standardFormat))
                        .ProcessAsynchronously();

                    convertedFiles.Add(outputPath);
                }

                parent.ServiceLog("Meme compilation video joined.");
                return FFMpeg.Join(videoOutputPath, convertedFiles.ToArray());
            }
            finally
            {
                // Clean up temp files
                foreach (var file in convertedFiles)
                {
                    if (File.Exists(file))
                    {
                        File.Delete(file);
                    }
                }
                if (Directory.Exists(tempDir))
                {

                    Directory.Delete(tempDir, true);
                }
            }
        }
    }
}
