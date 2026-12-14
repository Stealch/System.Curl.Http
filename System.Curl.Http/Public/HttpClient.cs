#nullable enable

using System;
using System.Collections.Generic;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using System.Curl.Http.Internal;

namespace System.Curl.Http
{
    /// <summary>
    /// HTTP-клиент для отправки запросов и получения ответов.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Модель повторяет <c>System.Net.Http.HttpClient</c>.
    /// </para>
    /// <para>
    /// Экземпляр можно использовать многократно. Для параллельных запросов
    /// один <see cref="HttpClient"/> потокобезопасен (транспорт — нет).
    /// </para>
    /// <para>
    /// После <see cref="Dispose"/> экземпляр непригоден к использованию.
    /// </para>
    /// </remarks>
    public class HttpClient : IDisposable
    {
        private const int DefaultTimeoutSeconds = 100;

        private readonly HttpMessageHandler _handler;
        private readonly bool _disposeHandler;
        private readonly object _pendingLock = new object();
        private readonly HashSet<CancellationTokenSource> _pendingRequests = new HashSet<CancellationTokenSource>();
        private HttpRequestHeaders? _defaultRequestHeaders;
        private bool _disposed;
        private TimeSpan _timeout;

        /// <summary>
        /// Создаёт клиент с обработчиком по умолчанию
        /// (<see cref="HttpClientHandler"/>, внутри — libcurl).
        /// </summary>
        public HttpClient()
            : this(new HttpClientHandler(), disposeHandler: true)
        {
        }

        /// <summary>
        /// Создаёт клиент с указанным обработчиком.
        /// </summary>
        /// <param name="handler">Обработчик. Не может быть <see langword="null"/>.</param>
        public HttpClient(HttpMessageHandler handler)
            : this(handler, disposeHandler: true)
        {
        }

        /// <summary>
        /// Создаёт клиент с указанным обработчиком и решает, освобождать ли
        /// обработчик при <see cref="Dispose"/>.
        /// </summary>
        /// <param name="handler">Обработчик. Не может быть <see langword="null"/>.</param>
        /// <param name="disposeHandler">
        /// <see langword="true"/> — освобождать обработчик при <see cref="Dispose"/>.
        /// </param>
        public HttpClient(HttpMessageHandler handler, bool disposeHandler)
        {
            _handler = handler ?? throw new ArgumentNullException(nameof(handler));
            _disposeHandler = disposeHandler;
            Timeout = TimeSpan.FromSeconds(DefaultTimeoutSeconds);
            MaxResponseContentBufferSize = int.MaxValue;
        }

        // ================================================================
        //  Свойства
        // ================================================================

        /// <summary>
        /// Базовый адрес для относительных URI запросов.
        /// </summary>
        public Uri? BaseAddress { get; set; }

        /// <summary>
        /// Заголовки, добавляемые к каждому запросу.
        /// </summary>
        public HttpRequestHeaders DefaultRequestHeaders => _defaultRequestHeaders ??= new HttpRequestHeaders();

        /// <summary>
        /// Таймаут запроса. По умолчанию 100 секунд.
        /// </summary>
        /// <remarks>
        /// <see cref="System.Threading.Timeout.InfiniteTimeSpan"/> отключает таймаут.
        /// Допустимые значения: положительный <see cref="TimeSpan"/> или
        /// <see cref="System.Threading.Timeout.InfiniteTimeSpan"/>.
        /// </remarks>
        /// <exception cref="ArgumentOutOfRangeException">
        /// Значение не положительное и не <see cref="System.Threading.Timeout.InfiniteTimeSpan"/>.
        /// </exception>
        public TimeSpan Timeout
        {
            get => _timeout;
            set
            {
                if (value != System.Threading.Timeout.InfiniteTimeSpan && value <= TimeSpan.Zero)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(value),
                        value,
                        "Timeout должен быть положительным или Timeout.InfiniteTimeSpan.");
                }

                _timeout = value;
            }
        }

        /// <summary>
        /// Максимальный размер буфера тела ответа. По умолчанию <see cref="int.MaxValue"/>.
        /// </summary>
        public long MaxResponseContentBufferSize { get; set; }

        // ================================================================
        //  SendAsync
        // ================================================================

        /// <summary>
        /// Отправляет запрос.
        /// </summary>
        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request)
        {
            return SendAsync(request, HttpCompletionOption.ResponseContentRead, CancellationToken.None);
        }

        /// <summary>
        /// Отправляет запрос с поддержкой отмены.
        /// </summary>
        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        }

        /// <summary>
        /// Отправляет запрос с указанной опцией завершения и поддержкой отмены.
        /// </summary>
        public async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            HttpCompletionOption completionOption,
            CancellationToken cancellationToken)
        {
            ThrowIfDisposed();

            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            // Применяем BaseAddress к относительному URI.
            PrepareRequestMessage(request);

            // Применяем заголовки по умолчанию, если они не заданы в запросе.
            ApplyDefaultRequestHeaders(request);

            // Прокидываем режим завершения в транспорт (CurlHttpMessageHandler).
            var completionKey = new HttpRequestOptionsKey<HttpCompletionOption>("System.Curl.Http.CompletionOption");
            request.Options.Set(completionKey, completionOption);

            // Настраиваем таймаут через CancellationTokenSource.
            using var timeoutCts = CreateTimeoutTokenSource(cancellationToken);
            var linkedToken = timeoutCts?.Token ?? cancellationToken;

            // Регистрируем запрос для CancelPendingRequests.
            var requestCts = CancellationTokenSource.CreateLinkedTokenSource(linkedToken);
            RegisterPending(requestCts);

            try
            {
                var response = await _handler.SendAsyncInternal(request, requestCts.Token).ConfigureAwait(false);
                response.RequestMessage = request;

                // При ResponseContentRead буферизуем тело целиком.
                if (completionOption == HttpCompletionOption.ResponseContentRead && response.Content != null)
                {
                    await response.Content.LoadIntoBufferAsync(MaxResponseContentBufferSize).ConfigureAwait(false);
                }

                return response;
            }
            catch (OperationCanceledException) when (
                timeoutCts?.IsCancellationRequested == true &&
                !cancellationToken.IsCancellationRequested)
            {
                // Отмена по таймауту (timeoutCts), а не пользователем (cancellationToken).
                // requestCts — linked с timeoutCts, поэтому тоже отменён; его не проверяем.
                throw new TaskCanceledException(
                    $"Запрос превысил таймаут {Timeout}.",
                    new TimeoutException());
            }
            finally
            {
                UnregisterPending(requestCts);
                requestCts.Dispose();
            }
        }

        // ================================================================
        //  GetAsync
        // ================================================================

        /// <summary>GET-запрос.</summary>
        public Task<HttpResponseMessage> GetAsync(string? requestUri)
        {
            return GetAsync(CreateUri(requestUri));
        }

        /// <summary>GET-запрос.</summary>
        public Task<HttpResponseMessage> GetAsync(Uri? requestUri)
        {
            return GetAsync(requestUri, HttpCompletionOption.ResponseContentRead);
        }

        /// <summary>GET-запрос с указанной опцией завершения.</summary>
        public Task<HttpResponseMessage> GetAsync(string? requestUri, HttpCompletionOption completionOption)
        {
            return GetAsync(CreateUri(requestUri), completionOption);
        }

        /// <summary>GET-запрос с указанной опцией завершения.</summary>
        public Task<HttpResponseMessage> GetAsync(Uri? requestUri, HttpCompletionOption completionOption)
        {
            return GetAsync(requestUri, completionOption, CancellationToken.None);
        }

        /// <summary>GET-запрос с отменой.</summary>
        public Task<HttpResponseMessage> GetAsync(string? requestUri, CancellationToken cancellationToken)
        {
            return GetAsync(CreateUri(requestUri), cancellationToken);
        }

        /// <summary>GET-запрос с отменой.</summary>
        public Task<HttpResponseMessage> GetAsync(Uri? requestUri, CancellationToken cancellationToken)
        {
            return GetAsync(requestUri, HttpCompletionOption.ResponseContentRead, cancellationToken);
        }

        /// <summary>GET-запрос с опцией завершения и отменой.</summary>
        public Task<HttpResponseMessage> GetAsync(string? requestUri, HttpCompletionOption completionOption, CancellationToken cancellationToken)
        {
            return GetAsync(CreateUri(requestUri), completionOption, cancellationToken);
        }

        /// <summary>GET-запрос с опцией завершения и отменой.</summary>
        public Task<HttpResponseMessage> GetAsync(Uri? requestUri, HttpCompletionOption completionOption, CancellationToken cancellationToken)
        {
            return SendAsync(new HttpRequestMessage(HttpMethod.Get, requestUri), completionOption, cancellationToken);
        }

        // ================================================================
        //  PostAsync
        // ================================================================

        /// <summary>POST-запрос.</summary>
        public Task<HttpResponseMessage> PostAsync(string? requestUri, HttpContent? content)
        {
            return PostAsync(CreateUri(requestUri), content);
        }

        /// <summary>POST-запрос.</summary>
        public Task<HttpResponseMessage> PostAsync(Uri? requestUri, HttpContent? content)
        {
            return PostAsync(requestUri, content, CancellationToken.None);
        }

        /// <summary>POST-запрос с отменой.</summary>
        public Task<HttpResponseMessage> PostAsync(string? requestUri, HttpContent? content, CancellationToken cancellationToken)
        {
            return PostAsync(CreateUri(requestUri), content, cancellationToken);
        }

        /// <summary>POST-запрос с отменой.</summary>
        public Task<HttpResponseMessage> PostAsync(Uri? requestUri, HttpContent? content, CancellationToken cancellationToken)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, requestUri) { Content = content };
            return SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        }

        // ================================================================
        //  PutAsync
        // ================================================================

        /// <summary>PUT-запрос.</summary>
        public Task<HttpResponseMessage> PutAsync(string? requestUri, HttpContent? content)
        {
            return PutAsync(CreateUri(requestUri), content);
        }

        /// <summary>PUT-запрос.</summary>
        public Task<HttpResponseMessage> PutAsync(Uri? requestUri, HttpContent? content)
        {
            return PutAsync(requestUri, content, CancellationToken.None);
        }

        /// <summary>PUT-запрос с отменой.</summary>
        public Task<HttpResponseMessage> PutAsync(string? requestUri, HttpContent? content, CancellationToken cancellationToken)
        {
            return PutAsync(CreateUri(requestUri), content, cancellationToken);
        }

        /// <summary>PUT-запрос с отменой.</summary>
        public Task<HttpResponseMessage> PutAsync(Uri? requestUri, HttpContent? content, CancellationToken cancellationToken)
        {
            var request = new HttpRequestMessage(HttpMethod.Put, requestUri) { Content = content };
            return SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        }

        // ================================================================
        //  DeleteAsync
        // ================================================================

        /// <summary>DELETE-запрос.</summary>
        public Task<HttpResponseMessage> DeleteAsync(string? requestUri)
        {
            return DeleteAsync(CreateUri(requestUri));
        }

        /// <summary>DELETE-запрос.</summary>
        public Task<HttpResponseMessage> DeleteAsync(Uri? requestUri)
        {
            return DeleteAsync(requestUri, CancellationToken.None);
        }

        /// <summary>DELETE-запрос с отменой.</summary>
        public Task<HttpResponseMessage> DeleteAsync(string? requestUri, CancellationToken cancellationToken)
        {
            return DeleteAsync(CreateUri(requestUri), cancellationToken);
        }

        /// <summary>DELETE-запрос с отменой.</summary>
        public Task<HttpResponseMessage> DeleteAsync(Uri? requestUri, CancellationToken cancellationToken)
        {
            var request = new HttpRequestMessage(HttpMethod.Delete, requestUri);
            return SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        }

        // ================================================================
        //  PatchAsync
        // ================================================================

        /// <summary>PATCH-запрос.</summary>
        public Task<HttpResponseMessage> PatchAsync(string? requestUri, HttpContent? content)
        {
            return PatchAsync(CreateUri(requestUri), content);
        }

        /// <summary>PATCH-запрос.</summary>
        public Task<HttpResponseMessage> PatchAsync(Uri? requestUri, HttpContent? content)
        {
            return PatchAsync(requestUri, content, CancellationToken.None);
        }

        /// <summary>PATCH-запрос с отменой.</summary>
        public Task<HttpResponseMessage> PatchAsync(string? requestUri, HttpContent? content, CancellationToken cancellationToken)
        {
            return PatchAsync(CreateUri(requestUri), content, cancellationToken);
        }

        /// <summary>PATCH-запрос с отменой.</summary>
        public Task<HttpResponseMessage> PatchAsync(Uri? requestUri, HttpContent? content, CancellationToken cancellationToken)
        {
            var request = new HttpRequestMessage(HttpMethod.Patch, requestUri) { Content = content };
            return SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        }

        // ================================================================
        //  GetStringAsync / GetByteArrayAsync / GetStreamAsync
        // ================================================================

        /// <summary>GET-запрос, возвращает тело как строку.</summary>
        public async Task<string> GetStringAsync(string? requestUri)
        {
            using var response = await GetAsync(requestUri).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return response.Content != null
                ? await response.Content.ReadAsStringAsync().ConfigureAwait(false)
                : string.Empty;
        }

        /// <summary>GET-запрос, возвращает тело как строку.</summary>
        public async Task<string> GetStringAsync(Uri? requestUri)
        {
            using var response = await GetAsync(requestUri).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return response.Content != null
                ? await response.Content.ReadAsStringAsync().ConfigureAwait(false)
                : string.Empty;
        }

        /// <summary>GET-запрос, возвращает тело как массив байт.</summary>
        public async Task<byte[]> GetByteArrayAsync(string? requestUri)
        {
            using var response = await GetAsync(requestUri).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return response.Content != null
                ? await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false)
                : Array.Empty<byte>();
        }

        /// <summary>GET-запрос, возвращает тело как массив байт.</summary>
        public async Task<byte[]> GetByteArrayAsync(Uri? requestUri)
        {
            using var response = await GetAsync(requestUri).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return response.Content != null
                ? await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false)
                : Array.Empty<byte>();
        }

        /// <summary>GET-запрос, возвращает тело как поток.</summary>
        public async Task<System.IO.Stream> GetStreamAsync(string? requestUri)
        {
            var response = await GetAsync(requestUri, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return response.Stream ?? (response.Content != null
                ? await response.Content.ReadAsStreamAsync().ConfigureAwait(false)
                : System.IO.Stream.Null);
        }

        /// <summary>GET-запрос, возвращает тело как поток.</summary>
        public async Task<System.IO.Stream> GetStreamAsync(Uri? requestUri)
        {
            var response = await GetAsync(requestUri, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return response.Stream ?? (response.Content != null
                ? await response.Content.ReadAsStreamAsync().ConfigureAwait(false)
                : System.IO.Stream.Null);
        }

        // ================================================================
        //  CancelPendingRequests / Dispose
        // ================================================================

        /// <summary>
        /// Отменяет все незавершённые запросы.
        /// </summary>
        /// <remarks>
        /// Каждый активный запрос имеет свой <see cref="CancellationTokenSource"/>,
        /// зарегистрированный в клиенте. Вызов отменяет все такие источники;
        /// запросы завершаются с <see cref="OperationCanceledException"/>.
        /// Отмена конкретного запроса по-прежнему доступна через
        /// <see cref="CancellationToken"/>.
        /// </remarks>
        public void CancelPendingRequests()
        {
            CancellationTokenSource[] pending;
            lock (_pendingLock)
            {
                pending = new CancellationTokenSource[_pendingRequests.Count];
                _pendingRequests.CopyTo(pending);
            }

            System.Curl.Http.Internal.Logger.Trace(
                "HttpClient",
                $"[cancelpending] active = {pending.Length}");

            foreach (var cts in pending)
            {
                try
                {
                    cts.Cancel();
                    System.Curl.Http.Internal.Logger.Trace(
                        "HttpClient",
                        "[cancelpending] cts.Cancel() called");
                }
                catch (ObjectDisposedException)
                {
                    // Запрос уже завершился — игнорируем.
                }
            }
        }

        /// <inheritdoc />
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Освобождает клиент и, если <c>disposeHandler == true</c>, обработчик.
        /// </summary>
        protected virtual void Dispose(bool disposing)
        {
            if (_disposed)
            {
                return;
            }

            if (disposing)
            {
                CancelPendingRequests();

                if (_disposeHandler)
                {
                    _handler.Dispose();
                }
            }

            _disposed = true;
        }

        // ================================================================
        //  Внутренняя реализация
        // ================================================================

        /// <summary>
        /// Регистрирует активный запрос для <see cref="CancelPendingRequests"/>.
        /// </summary>
        /// <param name="cts">Источник отмены запроса.</param>
        private void RegisterPending(CancellationTokenSource cts)
        {
            lock (_pendingLock)
            {
                _pendingRequests.Add(cts);
                Logger.Trace(
                    "HttpClient",
                    $"[registerpending] added, total = {_pendingRequests.Count}");
            }
        }

        /// <summary>
        /// Снимает запрос с учёта (после завершения).
        /// </summary>
        /// <param name="cts">Источник отмены запроса.</param>
        private void UnregisterPending(CancellationTokenSource cts)
        {
            lock (_pendingLock)
            {
                _pendingRequests.Remove(cts);
            }
        }

        /// <summary>
        /// Применяет <see cref="BaseAddress"/> к запросу: устанавливает URI,
        /// если он не задан, или разрешает относительный URI.
        /// </summary>
        /// <param name="request">HTTP-запрос.</param>
        /// <exception cref="InvalidOperationException">
        /// URI не задан, и <see cref="BaseAddress"/> не установлен.
        /// </exception>
        private void PrepareRequestMessage(HttpRequestMessage request)
        {
            if (request.RequestUri == null)
            {
                if (BaseAddress == null)
                {
                    throw new InvalidOperationException(
                        "URI запроса не задан, и BaseAddress не установлен.");
                }

                // BCL-семантика: если URI не задан, используется BaseAddress.
                request.RequestUri = BaseAddress;
                return;
            }

            if (BaseAddress != null && !request.RequestUri.IsAbsoluteUri)
            {
                request.RequestUri = new Uri(BaseAddress, request.RequestUri);
            }
        }

        private void ApplyDefaultRequestHeaders(HttpRequestMessage request)
        {
            if (_defaultRequestHeaders == null)
            {
                return;
            }

            foreach (var header in _defaultRequestHeaders)
            {
                if (!request.Headers.Contains(header.Key))
                {
                    request.Headers.Add(header.Key, header.Value);
                }
            }
        }

        private CancellationTokenSource? CreateTimeoutTokenSource(CancellationToken cancellationToken)
        {
            if (Timeout == System.Threading.Timeout.InfiniteTimeSpan)
            {
                return null;
            }

            var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(Timeout);
            return cts;
        }

        private Uri? CreateUri(string? requestUri)
        {
            if (string.IsNullOrEmpty(requestUri))
            {
                return null;
            }

            return new Uri(requestUri, UriKind.RelativeOrAbsolute);
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(GetType().FullName);
            }
        }
    }
}