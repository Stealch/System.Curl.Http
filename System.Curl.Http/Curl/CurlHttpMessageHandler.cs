#nullable enable

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using System.Curl.Http.Internal;
using System.Curl.Http.Interop;
using System.Curl.Http;
using System.Runtime.InteropServices;

namespace System.Curl.Http.Curl
{
    /// <summary>
    /// Обработчик HTTP-сообщений на основе libcurl. Единственный транспорт
    /// в <c>System.Curl.Http</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Модель — <c>System.Net.Http.SocketsHttpHandler</c> с той разницей, что
    /// транспорт — libcurl, а не сокеты .NET. Это позволяет использовать
    /// современный TLS на Windows 7 и выше независимо от Schannel.
    /// </para>
    /// <para>
    /// Свойства конфигурации прокидываются в <see cref="CurlEasySession"/>
    /// при каждом запросе.
    /// </para>
    /// </remarks>
    internal sealed class CurlHttpMessageHandler : HttpMessageHandler
    {
        private const string Category = "CurlHttpMessageHandler";
        private const int DefaultMaxRedirs = 50;

        // Lock для доступа к SslOptions (сертификаты могут меняться извне).
        private readonly object _sslOptionsLock = new object();

        // xferinfo-callback для отмены Perform (static — не собирается GC).
        private static readonly Delegates.curl_xferinfo_callback XferInfoCallback = OnXferInfo;

        // ================================================================
        //  Конфигурация транспорта
        // ================================================================

        /// <summary>
        /// Автоматически следовать редиректам. По умолчанию <see langword="true"/>.
        /// </summary>
        public bool FollowLocation { get; set; } = true;

        /// <summary>
        /// Максимальное число автоматических редиректов. По умолчанию 50.
        /// </summary>
        public int MaxRedirs { get; set; } = DefaultMaxRedirs;

        /// <summary>
        /// Автоматическая декомпрессия ответа.
        /// </summary>
        public DecompressionMethods AutomaticDecompression { get; set; } = DecompressionMethods.GZip | DecompressionMethods.Deflate;

        /// <summary>
        /// Использовать прокси.
        /// </summary>
        public bool UseProxy { get; set; }

        /// <summary>
        /// Прокси-сервер. Может быть <see langword="null"/>.
        /// </summary>
        public IWebProxy? Proxy { get; set; }

        /// <summary>
        /// Список хостов, для которых прокси обходится. Через запятую.
        /// </summary>
        public string? NoProxyList { get; set; }

        /// <summary>
        /// Тип прокси (HTTP, HTTPS, SOCKS4, SOCKS5 и т.д.).
        /// <see langword="null"/> — libcurl определит из схемы URL.
        /// </summary>
        public long? ProxyType { get; set; }

        /// <summary>
        /// Метод аутентификации на прокси (битовая маска из <see cref="CURLAUTH"/>).
        /// <see langword="null"/> — libcurl использует значение по умолчанию.
        /// </summary>
        public long? ProxyAuth { get; set; }

        /// <summary>
        /// Pre-proxy (SOCKS-прокси перед HTTP-прокси).
        /// </summary>
        public string? PreProxy { get; set; }

        /// <summary>
        /// Версия TLS для HTTPS-прокси (см. <see cref="CURL_SSLVERSION"/>).
        /// </summary>
        public long? ProxySslVersion { get; set; }

        /// <summary>
        /// Проверять сертификат HTTPS-прокси. По умолчанию <see langword="true"/>.
        /// </summary>
        public bool ProxySslVerifyPeer { get; set; } = true;

        /// <summary>
        /// Проверять имя хоста в сертификате HTTPS-прокси. По умолчанию <see langword="true"/>.
        /// </summary>
        public bool ProxySslVerifyHost { get; set; } = true;

        /// <summary>
        /// Путь к CA bundle для проверки HTTPS-прокси.
        /// </summary>
        public string? ProxyCaBundle { get; set; }

        /// <summary>
        /// Директория с CA для проверки HTTPS-прокси.
        /// </summary>
        public string? ProxyCaPath { get; set; }

        /// <summary>
        /// Путь к клиентскому сертификату для mutual TLS на прокси.
        /// </summary>
        public string? ProxyClientCert { get; set; }

        /// <summary>
        /// Тип клиентского сертификата прокси (PEM, DER).
        /// </summary>
        public string? ProxyClientCertType { get; set; }

        /// <summary>
        /// Путь к приватному ключу клиентского сертификата прокси.
        /// </summary>
        public string? ProxyClientKey { get; set; }

        /// <summary>
        /// Тип приватного ключа прокси (PEM, DER).
        /// </summary>
        public string? ProxyClientKeyType { get; set; }

        /// <summary>
        /// Пароль к приватному ключу прокси.
        /// </summary>
        public string? ProxyKeyPassword { get; set; }

        /// <summary>
        /// Порт прокси (если не указан в URL).
        /// </summary>
        public long? ProxyPort { get; set; }

        /// <summary>
        /// Учётные данные для аутентификации на прокси.
        /// </summary>
        public ICredentials? ProxyCredentials { get; set; }

        // ================================================================
        //  Общая конфигурация
        // ================================================================

        /// <summary>
        /// Использовать учётные данные по умолчанию. Пока не поддерживается.
        /// </summary>
        public bool UseDefaultCredentials { get; set; }

        /// <summary>
        /// Учётные данные. Пока не поддерживается.
        /// </summary>
        public ICredentials? Credentials { get; set; }

        /// <summary>
        /// Максимальное количество одновременных соединений на сервер.
        /// </summary>
        public int MaxConnectionsPerServer { get; set; } = int.MaxValue;

        /// <summary>
        /// Максимальный размер буфера тела запроса.
        /// </summary>
        public int MaxRequestContentBufferSize { get; set; } = int.MaxValue;

        /// <summary>
        /// Опции TLS.
        /// </summary>
        public SslClientAuthenticationOptions? SslOptions { get; set; }

        /// <summary>
        /// Callback для валидации сертификата сервера.
        /// </summary>
        /// <remarks>
        /// <b>Пока не подключён к libcurl.</b> Свойство сохраняется для
        /// совместимости с BCL, но фактически не вызывается.
        /// </remarks>
        public Func<HttpRequestMessage, X509Certificate2?, X509Chain?, SslPolicyErrors, bool>? ServerCertificateCustomValidationCallback { get; set; }

        // ================================================================
        //  SendAsync
        // ================================================================

        /// <inheritdoc />
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            ThrowIfDisposed();

            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            var completionOption = GetCompletionOption(request);

            if (completionOption == HttpCompletionOption.ResponseHeadersRead)
            {
                return await SendStreamingAsync(request, cancellationToken).ConfigureAwait(false);
            }

            return await SendBufferedAsync(request, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Буферизующий путь (ResponseContentRead): тело целиком в памяти.
        /// </summary>
        private async Task<HttpResponseMessage> SendBufferedAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            using var session = new CurlEasySession();
            using var parser = new HttpResponseParser();

            // Локальный blob клиентского сертификата — живёт до конца запроса.
            ClientCertBlob? clientCertBlob = null;

            // Scope на CancellationToken для xferinfo-отмены (живёт до конца запроса).
            var ctScope = GCHandleScope.Alloc(cancellationToken);

            try
            {
                await HttpRequestMapper.MapAsync(request, session, cancellationToken).ConfigureAwait(false);
                ApplyTransportOptions(session, request.RequestUri);
                ApplyCaBundle(session);

                clientCertBlob = ApplyClientCertificates(session);

                // Ставим ERRORBUFFER до Perform: при ошибке BuildException
                // прочитает детали (например, точную причину TLS-хендшейка).
                session.SetErrorBuffer();

                // xferinfo-отмена: прерывает Perform при отмене CancellationToken.
                session.SetXferInfoCallback(XferInfoCallback, ctScope.Handle);

                session.SetWriteCallback(parser.WriteCallback, parser.WriteUserData);
                session.SetHeaderCallback(parser.HeaderCallback, parser.HeaderUserData);

                cancellationToken.ThrowIfCancellationRequested();

                // Perform — синхронный (curl_easy_perform), поэтому в Task.Run,
                // чтобы не блокировать вызывающий поток (иначе параллельные запросы
                // выполняются последовательно и CancelPendingRequests не видит активных).
                await Task.Run(() => session.Perform(), cancellationToken).ConfigureAwait(false);

                var statusCode = session.GetResponseCode();
                var parsed = parser.Complete();
                var response = BuildResponse(request, parsed, statusCode);

                Logger.Trace(Category,
                    $"Ответ получен (buffered): {statusCode} {parsed.ReasonPhrase}, " +
                    $"тело {parsed.Body.Length} байт.");

                return response;
            }
            catch (CurlException ex)
            {
                // Отмена через xferinfo → CURLE_ABORTED_BY_CALLBACK (42).
                // Пробрасываем как OperationCanceledException, если токен отменён.
                if (ex.Code == CURLcode.CURLE_ABORTED_BY_CALLBACK && cancellationToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException(cancellationToken);
                }

                Logger.Error(Category, "Ошибка libcurl при выполнении запроса.", ex);
                throw new HttpRequestException(
                    $"Ошибка HTTP-запроса: {ex.Message}",
                    ex,
                    null);
            }
            finally
            {
                ctScope.Dispose();
                clientCertBlob?.Dispose();
            }
        }

        /// <summary>
        /// Стриминговый путь (ResponseHeadersRead): возвращает ответ после
        /// заголовков, тело читается потоком по мере поступления через multi.
        /// </summary>
        private async Task<HttpResponseMessage> SendStreamingAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var session = new CurlEasySession();
            var stream = new CurlResponseStream();
            var parser = new HttpResponseParser(stream);
            var multi = new CurlMultiSession();

            // Локальный blob клиентского сертификата — живёт до конца запроса.
            ClientCertBlob? clientCertBlob = null;

            var streamCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            stream.Disposed += () =>
            {
                try { streamCts.Cancel(); } catch { /* ignore */ }
            };

            try
            {
                await HttpRequestMapper.MapAsync(request, session, cancellationToken).ConfigureAwait(false);
                ApplyTransportOptions(session, request.RequestUri);
                ApplyCaBundle(session);

                clientCertBlob = ApplyClientCertificates(session);

                // Ставим ERRORBUFFER до Perform: при ошибке BuildException
                // прочитает детали (например, точную причину TLS-хендшейка).
                session.SetErrorBuffer();

                session.SetPipeWait(true);

                session.SetWriteCallback(parser.WriteCallback, parser.WriteUserData);
                session.SetHeaderCallback(parser.HeaderCallback, parser.HeaderUserData);

                cancellationToken.ThrowIfCancellationRequested();

                var performTask = Task.Run(
                    () => multi.PerformAsync(session.Handle, streamCts.Token),
                    CancellationToken.None);

                var completed = await Task.WhenAny(parser.HeadersReady, performTask).ConfigureAwait(false);

                if (completed == performTask && !parser.HeadersReady.IsCompleted)
                {
                    var code = await performTask.ConfigureAwait(false);
                    if (code != CURLcode.CURLE_OK)
                    {
                        throw BuildCurlException("StreamingPerform", code);
                    }

                    var parsedEmpty = parser.Complete();
                    var responseEmpty = BuildResponse(request, parsedEmpty, parsedEmpty.StatusCode);
                    CleanupStreaming(session, parser, multi);
                    streamCts.Dispose();
                    clientCertBlob?.Dispose();
                    return responseEmpty;
                }

                var statusCode = parser.Response.StatusCode;
                var content = new StreamingHttpContent(stream);

                if (!performTask.IsCompleted)
                {
                    _ = performTask.ContinueWith(t =>
                    {
                        try
                        {
                            if (t.IsFaulted)
                            {
                                var ex = t.Exception?.GetBaseException() ?? new HttpRequestException("Ошибка стриминга.");
                                stream.SetException(ex);
                            }
                            else if (t.IsCanceled)
                            {
                                stream.SetException(new TaskCanceledException("Стриминг отменён."));
                            }
                            else
                            {
                                var code = t.Result;
                                if (code != CURLcode.CURLE_OK)
                                {
                                    stream.SetException(BuildCurlException("StreamingPerform", code));
                                }
                                else
                                {
                                    parser.Complete();
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            stream.SetException(ex);
                        }
                        finally
                        {
                            CleanupStreaming(session, parser, multi);
                            streamCts.Dispose();
                            clientCertBlob?.Dispose();
                        }
                    }, TaskScheduler.Default);
                }
                else
                {
                    if (performTask.IsFaulted)
                    {
                        var ex = performTask.Exception?.GetBaseException() ?? new HttpRequestException("Ошибка стриминга.");
                        stream.SetException(ex);
                    }
                    else if (performTask.IsCanceled)
                    {
                        stream.SetException(new TaskCanceledException("Стриминг отменён."));
                    }
                    else
                    {
                        var code = performTask.Result;
                        if (code != CURLcode.CURLE_OK)
                        {
                            stream.SetException(BuildCurlException("StreamingPerform", code));
                        }
                        else
                        {
                            parser.Complete();
                        }
                    }

                    CleanupStreaming(session, parser, multi);
                    streamCts.Dispose();
                    clientCertBlob?.Dispose();
                }

                var response = BuildResponseWithContent(request, parser.Response, statusCode, content);

                response.Stream = stream;

                Logger.Trace(Category,
                    $"Ответ получен (streaming): {statusCode} {parser.Response.ReasonPhrase}.");

                return response;
            }
            catch (CurlException ex)
            {
                CleanupStreaming(session, parser, multi);
                streamCts.Dispose();
                clientCertBlob?.Dispose();
                Logger.Error(Category, "Ошибка libcurl при выполнении запроса (streaming).", ex);
                throw new HttpRequestException(
                    $"Ошибка HTTP-запроса: {ex.Message}",
                    ex,
                    null);
            }
            catch
            {
                CleanupStreaming(session, parser, multi);
                streamCts.Dispose();
                clientCertBlob?.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Освобождает ресурсы стримингового пути. Вызывается ровно один раз.
        /// </summary>
        private static void CleanupStreaming(
            CurlEasySession session,
            HttpResponseParser parser,
            CurlMultiSession multi)
        {
            try
            {
                multi.Dispose();
            }
            catch (Exception ex)
            {
                Logger.Warning(Category, "Ошибка при освобождении multi-сессии.", ex);
            }

            try
            {
                parser.Dispose();
            }
            catch (Exception ex)
            {
                Logger.Warning(Category, "Ошибка при освобождении парсера.", ex);
            }

            try
            {
                session.Dispose();
            }
            catch (Exception ex)
            {
                Logger.Warning(Category, "Ошибка при освобождении easy-сессии.", ex);
            }
        }

        /// <summary>
        /// Извлекает <see cref="HttpCompletionOption"/> из запроса.
        /// </summary>
        private static HttpCompletionOption GetCompletionOption(HttpRequestMessage request)
        {
            var key = new HttpRequestOptionsKey<HttpCompletionOption>("System.Curl.Http.CompletionOption");
            if (request.Options.TryGetValue(key, out var option))
            {
                return option;
            }

            return HttpCompletionOption.ResponseContentRead;
        }

        // ================================================================
        //  Применение конфигурации
        // ================================================================

        /// <summary>
        /// Применяет общие опции транспорта к сессии.
        /// </summary>
        /// <param name="session">Сессия libcurl.</param>
        /// <param name="requestUri">URI запроса (для прокси).</param>
        private void ApplyTransportOptions(CurlEasySession session, Uri? requestUri)
        {
            session.SetFollowLocation(FollowLocation);

            if (FollowLocation && MaxRedirs > 0)
            {
                session.SetMaxRedirs(MaxRedirs);
            }

            var encoding = BuildAcceptEncoding(AutomaticDecompression);
            if (!string.IsNullOrEmpty(encoding))
            {
                session.SetAcceptEncoding(encoding!);
            }

            ApplyProxy(session, requestUri);
            ApplyAuthentication(session, requestUri);
        }

        /// <summary>
        /// Применяет настройки прокси к сессии.
        /// </summary>
        /// <param name="session">Сессия libcurl.</param>
        /// <param name="requestUri">URI запроса.</param>
        private void ApplyProxy(CurlEasySession session, Uri? requestUri)
        {
            if (!UseProxy)
            {
                return;
            }

            if (!string.IsNullOrEmpty(PreProxy))
            {
                session.SetPreProxy(PreProxy!);
            }

            var proxyUrl = ResolveProxyUrl(requestUri);
            if (string.IsNullOrEmpty(proxyUrl))
            {
                return;
            }

            session.SetProxy(proxyUrl!);

            if (ProxyType.HasValue)
            {
                session.SetProxyType(ProxyType.Value);
            }

            if (ProxyPort.HasValue)
            {
                session.SetProxyPort(ProxyPort.Value);
            }

            session.SetHttpProxyTunnel(true);

            if (!string.IsNullOrEmpty(NoProxyList))
            {
                session.SetNoProxy(NoProxyList!);
            }

            ApplyProxyCredentials(session, requestUri);
            ApplyProxyTlsOptions(session);

            Logger.Trace(Category, $"Прокси применён: {proxyUrl}");
        }

        /// <summary>
        /// Применяет учётные данные сервера (Basic или Negotiate).
        /// </summary>
        /// <param name="session">Сессия libcurl.</param>
        /// <param name="requestUri">URI запроса.</param>
        private void ApplyAuthentication(CurlEasySession session, Uri? requestUri)
        {
            if (UseDefaultCredentials)
            {
                ApplyUseDefaultCredentials(session);
                return;
            }

            if (Credentials != null)
            {
                ApplyCredentials(session, requestUri);
            }
        }

        /// <summary>
        /// Разрешает URL прокси через <see cref="Proxy"/>.
        /// </summary>
        /// <param name="requestUri">URI запроса.</param>
        /// <returns>URL прокси или <see langword="null"/>.</returns>
        private string? ResolveProxyUrl(Uri? requestUri)
        {
            if (Proxy != null && requestUri != null)
            {
                var proxyUri = Proxy.GetProxy(requestUri);
                if (proxyUri != null)
                {
                    return proxyUri.ToString();
                }
            }

            return null;
        }

        /// <summary>
        /// Применяет учётные данные прокси.
        /// </summary>
        /// <param name="session">Сессия libcurl.</param>
        /// <param name="requestUri">URI запроса.</param>
        private void ApplyProxyCredentials(CurlEasySession session, Uri? requestUri)
        {
            if (ProxyCredentials == null || requestUri == null)
            {
                return;
            }

            var networkCredential = ProxyCredentials.GetCredential(requestUri, "Basic");
            if (networkCredential == null)
            {
                return;
            }

            var user = networkCredential.UserName ?? string.Empty;
            var password = networkCredential.Password ?? string.Empty;
            session.SetProxyCredentials($"{user}:{password}");

            var authMask = ProxyAuth ?? CURLAUTH.ANY;
            session.SetProxyAuth(authMask);
        }

        /// <summary>
        /// Применяет TLS-настройки HTTPS-прокси.
        /// </summary>
        /// <param name="session">Сессия libcurl.</param>
        private void ApplyProxyTlsOptions(CurlEasySession session)
        {
            if (ProxySslVersion.HasValue)
            {
                session.SetProxySslVersion(ProxySslVersion.Value);
            }

            session.SetProxySslVerifyPeer(ProxySslVerifyPeer);
            session.SetProxySslVerifyHost(ProxySslVerifyHost);

            if (!string.IsNullOrEmpty(ProxyCaBundle))
            {
                session.SetProxyCaBundle(ProxyCaBundle!);
            }

            if (!string.IsNullOrEmpty(ProxyCaPath))
            {
                session.SetProxyCaPath(ProxyCaPath!);
            }

            if (!string.IsNullOrEmpty(ProxyClientCert))
            {
                session.SetProxySslCert(ProxyClientCert!);

                if (!string.IsNullOrEmpty(ProxyClientCertType))
                {
                    session.SetProxySslCertType(ProxyClientCertType!);
                }
            }

            if (!string.IsNullOrEmpty(ProxyClientKey))
            {
                session.SetProxySslKey(ProxyClientKey!);

                if (!string.IsNullOrEmpty(ProxyClientKeyType))
                {
                    session.SetProxySslKeyType(ProxyClientKeyType!);
                }
            }

            if (!string.IsNullOrEmpty(ProxyKeyPassword))
            {
                session.SetProxyKeyPassword(ProxyKeyPassword!);
            }
        }

        /// <summary>
        /// Применяет учётные данные сервера (Basic).
        /// </summary>
        /// <param name="session">Сессия libcurl.</param>
        /// <param name="requestUri">URI запроса.</param>
        private void ApplyCredentials(CurlEasySession session, Uri? requestUri)
        {
            if (Credentials == null || requestUri == null)
            {
                return;
            }

            var networkCredential = Credentials.GetCredential(requestUri, "Basic");
            if (networkCredential == null)
            {
                return;
            }

            var user = networkCredential.UserName ?? string.Empty;
            var password = networkCredential.Password ?? string.Empty;

            session.SetUserPwd($"{user}:{password}");
            session.SetHttpAuth(CURLAUTH.BASIC);

            Logger.Trace(Category, "Учётные данные сервера применены (Basic).");
        }

        /// <summary>
        /// Применяет учётные данные Windows (Negotiate).
        /// </summary>
        /// <param name="session">Сессия libcurl.</param>
        private void ApplyUseDefaultCredentials(CurlEasySession session)
        {
            if (!UseDefaultCredentials)
            {
                return;
            }

            session.SetHttpAuth(CURLAUTH.NEGOTIATE);

            Logger.Trace(Category, "Аутентификация Windows (Negotiate) включена.");
        }

        /// <summary>
        /// Применяет клиентский сертификат (mTLS) к сессии.
        /// Возвращает локальный <see cref="ClientCertBlob"/>, который
        /// вызывающий обязан освободить после завершения запроса.
        /// </summary>
        /// <param name="session">Сессия libcurl.</param>
        /// <returns>Blob или <see langword="null"/>, если сертификата нет.</returns>
        private ClientCertBlob? ApplyClientCertificates(CurlEasySession session)
        {
            X509Certificate2? cert;
            lock (_sslOptionsLock)
            {
                var certificates = SslOptions?.ClientCertificates;
                if (certificates == null || certificates.Count == 0)
                {
                    return null;
                }

                cert = null;
                foreach (var c in certificates)
                {
                    if (c is X509Certificate2 x509 && x509.HasPrivateKey)
                    {
                        cert = x509;
                        break;
                    }
                }
            }

            if (cert == null)
            {
                Logger.Warning(Category, "ClientCertificates заданы, но ни один не имеет приватного ключа.");
                return null;
            }

            // Экспорт в PKCS#12 без пароля. Каждый запрос — свой blob,
            // без общего состояния в handler'е (нет гонки/утечки).
            var pfx = cert.Export(X509ContentType.Pkcs12);
            var blob = new ClientCertBlob(pfx);

            session.SetSslCertBlob(blob.Ptr);
            session.SetSslCertType("P12");

            Logger.Trace(Category, $"Клиентский сертификат применён (PKCS#12, {pfx.Length} байт).");

            return blob;
        }

        /// <summary>
        /// Применяет CA bundle из встроенных ресурсов.
        /// </summary>
        /// <param name="session">Сессия libcurl.</param>
        private static void ApplyCaBundle(CurlEasySession session)
        {
            var caBundlePath = Native.LibCurlLoader.GetCaBundlePath();
            if (!string.IsNullOrEmpty(caBundlePath) && System.IO.File.Exists(caBundlePath))
            {
                session.SetCaBundle(caBundlePath!);
            }
            else
            {
                Logger.Warning(Category, "CA bundle не найден, используется системное хранилище libcurl.");
            }
        }

        /// <summary>
        /// Строит строку <c>Accept-Encoding</c> из <see cref="AutomaticDecompression"/>.
        /// </summary>
        /// <param name="methods">Методы декомпрессии.</param>
        /// <returns>Строка или <see langword="null"/>.</returns>
        private static string? BuildAcceptEncoding(DecompressionMethods methods)
        {
            if (methods == DecompressionMethods.None)
            {
                return string.Empty;
            }

            var parts = new List<string>(2);

            if ((methods & DecompressionMethods.GZip) != 0)
            {
                parts.Add("gzip");
            }

            if ((methods & DecompressionMethods.Deflate) != 0)
            {
                parts.Add("deflate");
            }

            return parts.Count > 0 ? string.Join(", ", parts) : null;
        }

        // ================================================================
        //  Сборка ответа
        // ================================================================

        /// <summary>
        /// Строит <see cref="HttpResponseMessage"/> с буферизованным телом.
        /// </summary>
        /// <param name="request">Исходный запрос.</param>
        /// <param name="parsed">Распарсенный ответ.</param>
        /// <param name="statusCode">HTTP-статус.</param>
        /// <returns>Ответ.</returns>
        private static HttpResponseMessage BuildResponse(
            HttpRequestMessage request,
            ParsedHttpResponse parsed,
            long statusCode)
        {
            var response = BuildResponseWithContent(request, parsed, statusCode, null);

            if (parsed.Body.Length > 0)
            {
                var content = new ByteArrayContent(parsed.Body);
                MoveContentHeaders(response.Headers, content.Headers);

                if (content.Headers.ContentType == null)
                {
                    content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                }

                response.Content = content;
            }

            return response;
        }

        /// <summary>
        /// Строит <see cref="HttpResponseMessage"/> с указанным телом.
        /// </summary>
        /// <param name="request">Исходный запрос.</param>
        /// <param name="parsed">Распарсенный ответ.</param>
        /// <param name="statusCode">HTTP-статус.</param>
        /// <param name="content">Тело (или <see langword="null"/>).</param>
        /// <returns>Ответ.</returns>
        private static HttpResponseMessage BuildResponseWithContent(
            HttpRequestMessage request,
            ParsedHttpResponse parsed,
            long statusCode,
            HttpContent? content)
        {
            var response = new HttpResponseMessage((HttpStatusCode)statusCode)
            {
                ReasonPhrase = parsed.ReasonPhrase,
                RequestMessage = request,
                Version = ParseHttpVersion(parsed.HttpVersion),
                Content = content,
            };

            foreach (var header in parsed.Headers)
            {
                foreach (var value in header.Value)
                {
                    response.Headers.Add(header.Key, value);
                }
            }

            if (content != null)
            {
                MoveContentHeaders(response.Headers, content.Headers);
            }

            // Trailing-заголовки (chunked trailers) — в отдельную коллекцию.
            foreach (var trailer in parsed.TrailingHeaders)
            {
                foreach (var value in trailer.Value)
                {
                    response.TrailingHeaders.Add(trailer.Key, value);
                }
            }

            return response;
        }

        /// <summary>
        /// Переносит content-заголовки из <see cref="HttpResponseHeaders"/>
        /// в <see cref="HttpContentHeaders"/>.
        /// </summary>
        /// <param name="source">Заголовки ответа.</param>
        /// <param name="target">Заголовки тела.</param>
        private static void MoveContentHeaders(HttpResponseHeaders source, HttpContentHeaders target)
        {
            var contentHeaderNames = new[]
            {
                "Content-Type",
                "Content-Length",
                "Content-Encoding",
                "Content-Language",
                "Content-Location",
                "Content-Range",
                "Content-MD5",
                "Content-Disposition",
                "Allow",
                "Expires",
                "Last-Modified",
            };

            foreach (var name in contentHeaderNames)
            {
                if (!source.TryGetValues(name, out var values) || values == null)
                {
                    continue;
                }

                foreach (var value in values)
                {
                    target.Add(name, value);
                }

                source.Remove(name);
            }
        }

        /// <summary>
        /// Парсит версию HTTP из строки.
        /// </summary>
        /// <param name="version">Строка версии (например, <c>"1.1"</c>).</param>
        /// <returns>Версия .NET.</returns>
        private static Version ParseHttpVersion(string version)
        {
            switch (version)
            {
                case "1.0":
                    return System.Net.HttpVersion.Version10;
                case "1.1":
                    return System.Net.HttpVersion.Version11;
                case "2":
                case "2.0":
                    return new Version(2, 0);
                case "3":
                case "3.0":
                    return new Version(3, 0);
                default:
                    return System.Net.HttpVersion.Version11;
            }
        }

        /// <summary>
        /// Строит <see cref="CurlException"/> по коду libcurl.
        /// </summary>
        /// <param name="operation">Имя операции.</param>
        /// <param name="code">Код ошибки libcurl.</param>
        /// <returns>Исключение.</returns>
        private static CurlException BuildCurlException(string operation, CURLcode code)
        {
            return new CurlException(operation, code, $"libcurl error: {code} ({(int)code})");
        }

        /// <summary>
        /// xferinfo-callback: прерывает <c>Perform</c>, если <see cref="CancellationToken"/>
        /// (переданный через <c>CURLOPT_XFERINFODATA</c>) отменён.
        /// </summary>
        /// <returns><c>0</c> — продолжить, <c>1</c> — прервать (<c>CURLE_ABORTED_BY_CALLBACK</c>).</returns>
        private static int OnXferInfo(IntPtr clientp, long dltotal, long dlnow, long ultotal, long ulnow)
        {
            if (clientp == IntPtr.Zero)
            {
                Logger.Trace(Category, "[xferinfo] clientp == Zero");
                return 0;
            }

            var handle = GCHandle.FromIntPtr(clientp);
            if (handle.Target is CancellationToken ct)
            {
                Logger.Trace(Category,
                    $"[xferinfo] ct.IsCancellationRequested = {ct.IsCancellationRequested}");

                if (ct.IsCancellationRequested)
                {
                    Logger.Trace(Category, "[xferinfo] cancellation requested — aborting Perform");
                    return 1; // abort → CURLE_ABORTED_BY_CALLBACK
                }
            }
            else
            {
                Logger.Trace(Category,
                    $"[xferinfo] handle.Target = {handle.Target?.GetType().Name ?? "null"} (expected CancellationToken)");
            }

            return 0;
        }

        // ================================================================
        //  ClientCertBlob — локальный blob сертификата
        // ================================================================

        /// <summary>
        /// Локальный <c>curl_blob</c> для клиентского сертификата (mTLS).
        /// Владеет pinned-буфером и неуправляемой памятью; освобождается
        /// после завершения запроса. Изолирован от других запросов —
        /// нет общего состояния в handler'е (нет гонки/утечки).
        /// </summary>
        private sealed class ClientCertBlob : IDisposable
        {
            private GCHandle _handle;
            private IntPtr _ptr;

            /// <summary>
            /// Создаёт blob из PKCS#12-данных.
            /// </summary>
            /// <param name="pfx">PKCS#12-данные сертификата.</param>
            public ClientCertBlob(byte[] pfx)
            {
                _handle = GCHandle.Alloc(pfx, GCHandleType.Pinned);

                var blob = new Curl_blob
                {
                    data = _handle.AddrOfPinnedObject(),
                    len = (UIntPtr)(uint)pfx.Length,
                    flags = CURL_BLOB.NOCOPY,
                };

                _ptr = Marshal.AllocHGlobal(Marshal.SizeOf<Curl_blob>());
                Marshal.StructureToPtr(blob, _ptr, false);
            }

            /// <summary>
            /// Указатель на структуру <c>curl_blob</c>.
            /// </summary>
            public IntPtr Ptr => _ptr;

            /// <inheritdoc />
            public void Dispose()
            {
                if (_ptr != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(_ptr);
                    _ptr = IntPtr.Zero;
                }

                if (_handle.IsAllocated)
                {
                    _handle.Free();
                }
            }
        }

        // ================================================================
        //  Освобождение
        // ================================================================

        /// <inheritdoc />
        protected override void Dispose(bool disposing)
        {
            // Локальные blob'ы освобождаются в SendBufferedAsync/SendStreamingAsync,
            // общих ресурсов сертификатов в handler'е нет.
            base.Dispose(disposing);
        }
    }
}