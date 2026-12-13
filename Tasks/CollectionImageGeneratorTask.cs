using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.CollectionImageGenerator.Services;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;
using SixLabors.ImageSharp;

namespace Jellyfin.Plugin.CollectionImageGenerator.Tasks
{
    /// <summary>
    /// Task that generates images for collections.
    /// </summary>
    public class CollectionImageGeneratorTask : IScheduledTask
    {
        private static readonly object SyncRoot = new object();

        private readonly ILogger<CollectionImageGeneratorTask> _logger;
        private readonly ILibraryManager _libraryManager;
        private readonly ICollageGeneratorService _collageGeneratorService;
        private readonly IImagePersistenceService _imagePersistenceService;
        private readonly IImageProcessor? _imageProcessor;
        private readonly IMediaEncoder? _mediaEncoder;

        /// <summary>
        /// Initializes a new instance of the <see cref="CollectionImageGeneratorTask"/> class.
        /// </summary>
        /// <param name="logger">Instance of the <see cref="ILogger{CollectionImageGeneratorTask}"/> interface.</param>
        /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
        /// <param name="collageGeneratorService">Instance of the <see cref="ICollageGeneratorService"/> interface.</param>
        /// <param name="imagePersistenceService">Instance of the <see cref="IImagePersistenceService"/> interface.</param>
        /// <param name="imageProcessor">Optional instance of the <see cref="IImageProcessor"/> interface.</param>
        /// <param name="mediaEncoder">Optional instance of the <see cref="IMediaEncoder"/> interface.</param>
        public CollectionImageGeneratorTask(
            ILogger<CollectionImageGeneratorTask> logger,
            ILibraryManager libraryManager,
            ICollageGeneratorService collageGeneratorService,
            IImagePersistenceService imagePersistenceService,
            IImageProcessor? imageProcessor = null,
            IMediaEncoder? mediaEncoder = null)
        {
            _logger = logger;
            _libraryManager = libraryManager;
            _collageGeneratorService = collageGeneratorService;
            _imagePersistenceService = imagePersistenceService;
            _imageProcessor = imageProcessor;
            _mediaEncoder = mediaEncoder;
        }

        /// <inheritdoc />
        public string Name => "Generate Collection Images";

        /// <inheritdoc />
        public string Key => "CollectionImageGeneratorTask";

        /// <inheritdoc />
        public string Description => "Generates collage images for collections without images";

        /// <inheritdoc />
        public string Category => "Library";

        private static bool ForceOverwriteNextRun { get; set; }

        /// <inheritdoc />
        public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
        {
            _logger.LogInformation("Starting collection image generation task");

            var config = Plugin.Instance!.Configuration;
            var overwriteExisting = ConsumeForceOverwrite();
            var collections = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.BoxSet },
            });

            var totalCollections = collections.Count;
            var processedCount = 0;
            var skippedCount = 0;
            var generatedCount = 0;

            _logger.LogInformation("Found {Total} collections to evaluate", totalCollections);

            foreach (var collection in collections)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                try
                {
                    var boxSet = (BoxSet)collection;

                    if (!overwriteExisting && !string.IsNullOrEmpty(boxSet.PrimaryImagePath))
                    {
                        skippedCount++;
                    }
                    else
                    {
                        await GenerateImageForCollectionAsync(boxSet, config.MaxImagesInCollage, cancellationToken).ConfigureAwait(false);
                        generatedCount++;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error processing collection {Name}", collection.Name);
                }

                processedCount++;
                progress.Report(100.0 * processedCount / totalCollections);
            }

            _logger.LogInformation(
                "Collection image generation task completed. Found {Total} collections, {Skipped} already have images, {Generated} generated",
                totalCollections,
                skippedCount,
                generatedCount);
        }

        /// <inheritdoc />
        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        {
            var config = Plugin.Instance!.Configuration;

            if (!config.EnableScheduledTask)
            {
                yield break;
            }

            if (TimeSpan.TryParse(config.ScheduledTaskTimeOfDay, out var time))
            {
                yield return new TaskTriggerInfo
                {
                    Type = TaskTriggerInfoType.DailyTrigger,
                    TimeOfDayTicks = time.Ticks,
                };
            }
            else
            {
                yield return new TaskTriggerInfo
                {
                    Type = TaskTriggerInfoType.DailyTrigger,
                    TimeOfDayTicks = TimeSpan.FromHours(3).Ticks,
                };
            }
        }

        /// <summary>
        /// Requests that the next task execution overwrite existing collection images.
        /// </summary>
        internal static void RequestForceOverwrite()
        {
            lock (SyncRoot)
            {
                ForceOverwriteNextRun = true;
            }
        }

        /// <summary>
        /// Consumes and resets the force-overwrite flag.
        /// </summary>
        /// <returns><c>true</c> if overwrite was requested; otherwise, <c>false</c>.</returns>
        internal static bool ConsumeForceOverwrite()
        {
            lock (SyncRoot)
            {
                var value = ForceOverwriteNextRun;
                ForceOverwriteNextRun = false;
                return value;
            }
        }

        /// <summary>
        /// Selects sample items from a collection for collage generation.
        /// </summary>
        /// <param name="itemsWithImages">Items that have valid primary images.</param>
        /// <param name="maxImages">Maximum number of images to include.</param>
        /// <returns>The selected items for the collage.</returns>
        internal static List<BaseItem> SelectSampleItems(List<BaseItem> itemsWithImages, int maxImages)
        {
            var sampleSize = Math.Min(maxImages, itemsWithImages.Count);
            var sampleItems = itemsWithImages
                .OrderBy(_ => Guid.NewGuid())
                .Take(sampleSize)
                .ToList();

            if (sampleItems.Count == 2 && maxImages >= 4)
            {
                sampleItems.Add(sampleItems[1]);
                sampleItems.Add(sampleItems[0]);
            }
            else
            {
                while (sampleItems.Count > 1 && sampleItems.Count < 4)
                {
                    sampleItems.Add(sampleItems[sampleItems.Count % itemsWithImages.Count]);
                }
            }

            return sampleItems;
        }

        /// <summary>
        /// Resolves a readable image path for an item, converting unsupported formats when needed.
        /// </summary>
        /// <param name="item">The item whose primary image is being resolved.</param>
        /// <param name="tempFiles">List collecting temporary files to clean up after collage generation.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A readable image path.</returns>
        internal async Task<string> ResolveReadableImagePathAsync(BaseItem item, List<string> tempFiles, CancellationToken cancellationToken)
        {
            var originalPath = item.PrimaryImagePath!;
            try
            {
                _ = await Image.IdentifyAsync(originalPath, cancellationToken).ConfigureAwait(false);
                return originalPath;
            }
            catch (UnknownImageFormatException)
            {
                if (_imageProcessor != null)
                {
                    try
                    {
                        var imageInfo = item.GetImageInfo(ImageType.Primary, 0);
                        if (imageInfo != null)
                        {
                            var (processedPath, _, _) = await _imageProcessor.ProcessImage(new ImageProcessingOptions
                            {
                                ItemId = item.Id,
                                Item = item,
                                Image = imageInfo,
                                ImageIndex = 0,
                                MaxWidth = 1000,
                                Quality = 95,
                                SupportedOutputFormats = new[] { ImageFormat.Jpg },
                            }).ConfigureAwait(false);

                            if (!string.IsNullOrEmpty(processedPath) && File.Exists(processedPath))
                            {
                                _ = await Image.IdentifyAsync(processedPath, cancellationToken).ConfigureAwait(false);
                                _logger.LogDebug("Converted unsupported image format at {OriginalPath} via Jellyfin IImageProcessor", originalPath);
                                return processedPath;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "IImageProcessor fallback conversion failed for {Path}", originalPath);
                    }
                }

                var ffmpegPath = !string.IsNullOrEmpty(_mediaEncoder?.EncoderPath) ? _mediaEncoder.EncoderPath : "ffmpeg";
                var tempPng = Path.Combine(Path.GetTempPath(), $"collage_src_{Path.GetRandomFileName()}.png");
                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = ffmpegPath,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                    };
                    psi.ArgumentList.Add("-y");
                    psi.ArgumentList.Add("-i");
                    psi.ArgumentList.Add(originalPath);
                    psi.ArgumentList.Add("-frames:v");
                    psi.ArgumentList.Add("1");
                    psi.ArgumentList.Add(tempPng);

                    using var process = Process.Start(psi);
                    if (process != null)
                    {
                        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                        if (process.ExitCode == 0 && File.Exists(tempPng))
                        {
                            tempFiles.Add(tempPng);
                            _logger.LogDebug("Converted unsupported image format at {OriginalPath} via ffmpeg", originalPath);
                            return tempPng;
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "ffmpeg fallback conversion failed for {Path}", originalPath);
                }

                return originalPath;
            }
        }

        private async Task GenerateImageForCollectionAsync(BoxSet boxSet, int maxImages, CancellationToken cancellationToken)
        {
            _logger.LogInformation("Generating image for collection: {Name}", boxSet.Name);

            var collectionItems = boxSet.GetLinkedChildren().ToList();
            var itemsWithImages = collectionItems
                .Where(i => !string.IsNullOrEmpty(i.PrimaryImagePath) && File.Exists(i.PrimaryImagePath))
                .ToList();

            _logger.LogDebug("Collection {Name} has {Total} items, {WithImages} with valid images", boxSet.Name, collectionItems.Count, itemsWithImages.Count);

            if (itemsWithImages.Count == 0)
            {
                _logger.LogInformation("No items with images found in collection: {Name}", boxSet.Name);
                return;
            }

            var sampleItems = SelectSampleItems(itemsWithImages, maxImages);
            var tempFiles = new List<string>();
            try
            {
                var imagePaths = new List<string>(sampleItems.Count);
                foreach (var item in sampleItems)
                {
                    imagePaths.Add(await ResolveReadableImagePathAsync(item, tempFiles, cancellationToken).ConfigureAwait(false));
                }

                _logger.LogDebug("Selected {Count} items for collage in collection {Name}", sampleItems.Count, boxSet.Name);

                using var collageStream = await _collageGeneratorService.GenerateCollageAsync(imagePaths, cancellationToken).ConfigureAwait(false);
                await _imagePersistenceService.SaveCollectionImageAsync(boxSet, collageStream, cancellationToken).ConfigureAwait(false);

                _logger.LogInformation("Successfully generated collage for collection: {Name}", boxSet.Name);
            }
            finally
            {
                foreach (var tempFile in tempFiles)
                {
                    if (File.Exists(tempFile))
                    {
                        File.Delete(tempFile);
                    }
                }
            }
        }
    }
}
