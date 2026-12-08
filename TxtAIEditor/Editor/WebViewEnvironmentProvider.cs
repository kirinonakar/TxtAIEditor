using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;

namespace TxtAIEditor.Editor
{
    internal static class WebViewEnvironmentProvider
    {
        private static readonly object EnvironmentLock = new object();
        private static Task<CoreWebView2Environment>? _environmentTask;

        public static Task<CoreWebView2Environment> GetSharedAsync()
        {
            // 에디터 탭/프리뷰/터미널 WebView2가 동시에 초기화되면 같은 사용자 데이터
            // 폴더로 환경을 중복 생성하려다 간헐적으로 초기화가 실패한다.
            // 최초 한 번만 생성하고 이후 호출은 같은 작업 결과를 공유한다.
            lock (EnvironmentLock)
            {
                if (_environmentTask == null || _environmentTask.IsFaulted || _environmentTask.IsCanceled)
                {
                    _environmentTask = CreateEnvironmentAsync();
                }

                return _environmentTask;
            }
        }

        private static async Task<CoreWebView2Environment> CreateEnvironmentAsync()
        {
            try
            {
                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                return await CreateEnvironmentAsync(Path.Combine(localAppData, "TxtAIEditor", "WebView2Cache"));
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to create shared WebView2 environment: {ex.Message}");
            }

            string fallbackCacheFolder = Path.Combine(Path.GetTempPath(), "TxtAIEditor", "WebView2Cache");
            return await CreateEnvironmentAsync(fallbackCacheFolder);
        }

        private static async Task<CoreWebView2Environment> CreateEnvironmentAsync(string cacheFolder)
        {
            Directory.CreateDirectory(cacheFolder);
            return await CoreWebView2Environment.CreateWithOptionsAsync(null, cacheFolder, null);
        }
    }
}
