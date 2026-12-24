using Microsoft.Web.WebView2.Core;
using NexoraAI.Agent;
using Windows.Storage.Streams;

namespace NexoraAI;

public sealed partial class MainPage
{
    /// <summary>El agente usa el mismo WebView2 que ve el usuario; todo se ejecuta en el hilo de la interfaz.</summary>
    private sealed class PanelBrowser(MainPage page) : IPageBrowser
    {
        private Task<T> OnUi<T>(Func<Task<T>> work)
        {
            var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!page.DispatcherQueue.TryEnqueue(async () =>
                {
                    try { done.SetResult(await work()); }
                    catch (Exception error) { done.SetException(error); }
                }))
                done.SetException(new InvalidOperationException("la ventana de Nexora se está cerrando."));
            return done.Task;
        }

        public Task<string?> OpenAsync(Uri address, CancellationToken token) => OnUi<string?>(async () =>
        {
            page.SelectInspector(3);
            await page.EnsureBrowserAsync();
            if (!page._browserReady) return "no se pudo iniciar el navegador integrado (WebView2).";
            var loaded = new TaskCompletionSource<CoreWebView2NavigationCompletedEventArgs>();
            void Completed(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args) => loaded.TrySetResult(args);
            var core = page.Browser.CoreWebView2;
            core.NavigationCompleted += Completed;
            try
            {
                page.BrowserEmpty.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
                page.Browser.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
                core.Navigate(address.AbsoluteUri);
                var result = await loaded.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
                if (!result.IsSuccess && result.HttpStatusCode == 0) return $"no se pudo abrir {address}: {result.WebErrorStatus}.";
                return null;
            }
            catch (TimeoutException) { return $"{address} tardó más de 30 s en cargar."; }
            finally { core.NavigationCompleted -= Completed; }
        });

        public Task<Uri?> AddressAsync() => OnUi(() => Task.FromResult(
            page._browserReady && Uri.TryCreate(page.Browser.CoreWebView2.Source, UriKind.Absolute, out var url) && url.Scheme is "http" or "https" ? url : null));

        public Task<string> EvaluateAsync(string script, CancellationToken token) =>
            OnUi(() => page.Browser.CoreWebView2.ExecuteScriptAsync(script).AsTask()).WaitAsync(TimeSpan.FromSeconds(20), token);

        public Task<byte[]> CaptureAsync(CancellationToken token) => OnUi(async () =>
        {
            page.SelectInspector(3); // WebView2 solo dibuja si el panel está visible
            await Task.Delay(300, token);
            using var stream = new InMemoryRandomAccessStream();
            await page.Browser.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
            var bytes = new byte[stream.Size];
            using var reader = new DataReader(stream.GetInputStreamAt(0));
            await reader.LoadAsync((uint)stream.Size);
            reader.ReadBytes(bytes);
            return bytes;
        }).WaitAsync(TimeSpan.FromSeconds(20), token);
    }
}
