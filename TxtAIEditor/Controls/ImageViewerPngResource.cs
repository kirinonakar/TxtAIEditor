using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;
using TxtAIEditor.Core.Services;
using Windows.Storage.Streams;

namespace TxtAIEditor.Controls
{
    internal sealed class ImageViewerPngResource
    {
        // A separate resource keeps the PNG out of NavigateToString's size-limited HTML.
        private const string UrlPrefix = "https://txtaieditor-image-png.local/";
        private (string Url, string Path) _source;

        public ImageViewerPngResource(CoreWebView2 webView)
        {
            webView.AddWebResourceRequestedFilter(
                UrlPrefix + "*",
                CoreWebView2WebResourceContext.Image,
                CoreWebView2WebResourceRequestSourceKinds.Document);
            webView.WebResourceRequested += OnResourceRequested;
        }

        public string SetSource(string path)
        {
            string url = $"{UrlPrefix}{Guid.NewGuid():N}.png";
            _source = (url, path);
            return url;
        }

        private async void OnResourceRequested(CoreWebView2 sender, CoreWebView2WebResourceRequestedEventArgs args)
        {
            var source = _source;
            var deferral = args.GetDeferral();
            IRandomAccessStream? png = null;
            try
            {
                if (string.Equals(args.Request.Uri, source.Url, StringComparison.Ordinal))
                {
                    png = await Task.Run(() => ImageConversionService.OpenPngDisplayStreamAsync(source.Path));
                    args.Response = sender.Environment.CreateWebResourceResponse(
                        png, 200, "OK", "Content-Type: image/png\r\nCache-Control: no-store");
                    png = null; // WebView2 reads the stream after the handler returns.
                }
                else
                {
                    args.Response = sender.Environment.CreateWebResourceResponse(
                        PreviewWebResourceService.CreateEmptyResourceStream(), 404, "Not Found", string.Empty);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to serve the image preview: {ex.Message}");
                try
                {
                    args.Response = sender.Environment.CreateWebResourceResponse(
                        PreviewWebResourceService.CreateEmptyResourceStream(), 500, "Internal Server Error", string.Empty);
                }
                catch (Exception responseError)
                {
                    Debug.WriteLine($"Failed to return the image preview error: {responseError.Message}");
                }
            }
            finally
            {
                png?.Dispose();
                try
                {
                    deferral.Complete();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Failed to complete the image preview request: {ex.Message}");
                }
            }
        }
    }
}
