# System.Curl.Http

[![.NET Framework](https://img.shields.io/badge/.NET%20Framework-4.8-blue)](https://dotnet.microsoft.com/)
[![C#](https://img.shields.io/badge/C%23-8.0-purple)](https://docs.microsoft.com/en-us/dotnet/csharp/)
[![Platform](https://img.shields.io/badge/Platform-Win%207%20SP1%20%7C%208.1%20%7C%2010%20%7C%2011-lightgrey)](https://www.microsoft.com/windows)
[![License](https://img.shields.io/badge/License-MIT-green)](LICENSE)

🚀 **Drop-in HTTP-клиент для .NET Framework 4.8**, работающий через `libcurl` и `OpenSSL`. Предоставляет API, полностью совместимый с `System.Net.Http.HttpClient`, но использует собственный современный TLS-стек вместо системного Schannel.

---

## 📖 Зачем это нужно?

> **Проблема:** Стандартный `System.Net.Http.HttpClient` в .NET Framework 4.8 использует **Schannel** — системный TLS-стек Windows.
> - В **Windows 7** Schannel не поддерживает TLS 1.3.
> - В **Windows 8.1** поддержка ограничена.
> - Современные API (DeepSeek, OpenAI, Anthropic, Discord и др.) требуют TLS 1.2+ со строгим набором шифров, которые Schannel на старых системах часто не поддерживает, что приводит к ошибкам рукопожатия (handshake failures).

✅ **Решение:** `System.Curl.Http` несет с собой `libcurl` с `OpenSSL`. Это гарантирует работу **TLS 1.3, современных шифров и HTTP/2** на любой поддерживаемой версии Windows (начиная с Windows 7 SP1), полностью независимо от ограничений системного Schannel.

---

## 💻 Совместимость

| Платформа | Статус | Примечание |
| :--- | :---: | :--- |
| **Windows 7 SP1** | ✅ Полная | Основная целевая платформа |
| **Windows 8.1** | ✅ Полная | |
| **Windows 10 / 11** | ✅ Полная | |
| **.NET Framework** | ✅ 4.8 | |
| **C#** | ✅ 8.0 | |
| **Архитектура** | x86, x64 | ARM64 — в планах |

---

## 📦 Установка

1. Добавьте ссылку на `System.Curl.Http.dll` или установите NuGet-пакет.
2. Отдельные NuGet-пакеты **не требуются**: `System.Memory`, `System.Buffers`, `System.Numerics.Vectors`, `System.Runtime.CompilerServices.Unsafe`, `System.Threading.Tasks.Extensions` уже объединены в `System.Curl.Http.dll` (ILRepack).

> 💡 **Удобство:** Нативные библиотеки (`libcurl-x64.dll`, `libcurl-x86.dll`) и CA-бандл (`curl-ca-bundle.crt`) встроены в сборку как `EmbeddedResource`. Они автоматически распаковываются во временную директорию при первом обращении, ничего дополнительно скачивать не нужно.

---

## ⚡ Использование

Замена максимально тривиальна. Просто измените пространство имен в `using`. Весь остальной код остается без изменений.

```csharp
// Было: using System.Net.Http;
// Стало:
using System.Curl.Http;
using System;
using System.Threading.Tasks;

class Program
{
    static async Task Main()
    {
        var client = new HttpClient();

        // Современный API, который может не работать на Win7 через Schannel
        var response = await client.GetAsync("https://api.deepseek.com/v1/models");
        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadAsStringAsync();
        Console.WriteLine(body);
    }
}
```

> ℹ️ **Совет:** Если в одном файле нужен доступ к стандартному BCL-овскому `HttpClient` параллельно с новым, используйте полное имя: `System.Net.Http.HttpClient`.

---

## 🌊 Стриминг ответа (ResponseHeadersRead)

Для больших ответов, SSE, скачивания файлов используйте `HttpCompletionOption.ResponseHeadersRead` — заголовки возвращаются сразу, тело читается по мере поступления.

**Важно (ограничение .NET Framework 4.8):** стандартный `HttpContent.ReadAsStreamAsync()` в net48 буферизует тело целиком (в отличие от .NET Core/5+, где он отдаёт поток сразу). Поэтому для настоящего стриминга используется дополнительное свойство `HttpResponseMessage.Stream` — оно возвращает `Stream`, который отдаёт данные по мере поступления из libcurl (через `curl_multi_*`), без буферизации в памяти.

```csharp
using System.Curl.Http;
using System.IO;
using System;

class Program
{
    static async Task Main()
    {
        using var client = new HttpClient();
        var request = new HttpRequestMessage(HttpMethod.Get, "https://httpbin.org/stream/20");

        // Заголовки придут сразу, тело — по мере поступления
        using var response = await client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead);

        response.EnsureSuccessStatusCode();

        // Настоящий стриминг: response.Stream (доп. свойство, не BCL)
        Stream stream = response.Stream;

        var buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer, 0, buffer.Length)) > 0)
        {
            // Обрабатываем chunk по мере поступления (не ждём всё тело)
            Console.WriteLine($"Получено {read} байт");
        }
    }
}
```

### Что под капотом

- `curl_multi_*` (не `curl_easy_perform`) — неблокирующий цикл `curl_multi_poll` → `curl_multi_perform`.
- `CurlResponseStream` — producer/consumer поток: нативный `WRITEFUNCTION` кладёт чанки в очередь (`ConcurrentQueue` + `SemaphoreSlim`), читатель забирает через `ReadAsync`.
- `HttpResponseMessage.Stream` — этот поток; `Dispose` response освобождает его и останавливает multi-цикл (через `CancellationTokenSource`).
- BCL-совместимость сохранена: `response.Content.ReadAsStreamAsync()` / `ReadAsByteArrayAsync()` / `ReadAsStringAsync()` работают как обычно — но в net48 буферизуют тело (через `StreamingHttpContent.SerializeToStreamAsync`, который копирует поток в буфер). Это поведение BCL, не наше ограничение.

### Когда использовать что

| Сценарий | Метод | Поведение |
|---|---|---|
| Маленький ответ (JSON, текст) | `GetAsync` / `Content.ReadAsStringAsync()` | Буферизация (BCL-совместимо) |
| Большой ответ, SSE, файл | `SendAsync(..., ResponseHeadersRead)` + `response.Stream` | Настоящий стриминг (по мере поступления) |
| Нужен Stream в BCL-стиле | `Content.ReadAsStreamAsync()` | Буферизация (net48), но API совместим |

> ⚠️ Не вызывайте `response.Stream` после `response.Dispose()` — поток освобождается вместе с `response`. Читайте до `Dispose` (или не оборачивайте `response` в `using`, если поток нужен дольше).

---

## 🌐 Прокси

Прокси настраивается через `HttpClientHandler` (или `SocketsHttpHandler`), как в BCL.

```csharp
using System.Curl.Http;
using System.Curl.Http.Interop; // для CURLAUTH
using System.Net;

var handler = new HttpClientHandler
{
    UseProxy = true,
    Proxy = new WebProxy("http://proxy.example.com:8080"),
    // Список хостов, для которых прокси обходится (через запятую)
    // NoProxyList = "localhost,127.0.0.1,.internal",
};

using var client = new HttpClient(handler);
var response = await client.GetAsync("https://api.deepseek.com/v1/models");
```

### Поддерживаемые схемы прокси

- HTTP, HTTPS (`http://`, `https://`)
- SOCKS4, SOCKS4a (`socks4://`, `socks4a://`)
- SOCKS5, SOCKS5h (`socks5://`, `socks5h://` — `h` = разрешение DNS на стороне прокси)
- Pre-proxy (цепочка SOCKS → HTTP): `PreProxy` в `HttpClientHandler`

### Аутентификация на прокси

- `ProxyCredentials` (`ICredentials`) — Basic, NTLM, Negotiate, Bearer, AWS SigV4 (через `ProxyAuth` — битовая маска `CURLAUTH`).
- `ProxyAuth` — явная маска методов (`CURLAUTH.BASIC`, `CURLAUTH.NTLM`, `CURLAUTH.NEGOTIATE`, `CURLAUTH.BEARER`, `CURLAUTH.AWS_SIGV4`, `CURLAUTH.ANY`).

### TLS для HTTPS-прокси (отдельно от TLS к серверу)

- `ProxySslVerifyPeer` / `ProxySslVerifyHost` (по умолчанию `true`)
- `ProxyCaBundle` / `ProxyCaPath` — CA для проверки прокси
- `ProxySslVersion` — версия TLS для прокси
- `ProxyClientCert` / `ProxyClientKey` / `ProxyKeyPassword` — mTLS к прокси
- `ProxyPinnedPublicKey` — пиннинг ключа прокси

### Учётные данные сервера (не прокси)

- `Credentials` (`ICredentials`) — Basic
- `UseDefaultCredentials = true` — Negotiate / SPNEGO / Kerberos через SSPI (Windows)

```csharp
var handler = new HttpClientHandler
{
    UseProxy = true,
    Proxy = new WebProxy("socks5h://proxy.example.com:1080"),
    ProxyCredentials = new NetworkCredential("user", "pass"),
    ProxyAuth = CURLAUTH.BASIC | CURLAUTH.NTLM, // или CURLAUTH.ANY
    ProxySslVerifyPeer = true,
    ProxyCaBundle = @"C:\certs\proxy-ca.pem",
};

using var client = new HttpClient(handler);
```

> ℹ️ **Pre-proxy (цепочка SOCKS → HTTP)** — через `PreProxy` в `HttpClientHandler` (например, `PreProxy = "socks5://localhost:1080"` + `Proxy = "http://corp-proxy:8080"`). libcurl сначала подключится к SOCKS, затем через него — к HTTP-прокси.

---

## 🔄 Что подменяется, а что нет

Библиотека предоставляет собственные реализации ключевых типов в пространстве имен `System.Curl.Http`, которые полностью заменяют BCL-овские при соответствующем `using`.

### ✅ Подменяемые типы (`System.Curl.Http`)

* `HttpClient`, `HttpMessageHandler`, `HttpClientHandler`
* `SocketsHttpHandler` *(заглушка для совместимости кода)*
* `HttpRequestMessage`, `HttpResponseMessage` (включая доп. свойство `Stream` для настоящего стриминга)
* `HttpContent` и наследники (`StringContent`, `ByteArrayContent`, `StreamContent`, `FormUrlEncodedContent`, `MultipartFormDataContent`)
* `HttpRequestHeaders`, `HttpResponseHeaders`, `HttpContentHeaders`
* `HttpRequestOptions`, `HttpRequestOptionsKey<T>`
* `HttpMethod`, `HttpStatusCode`, `HttpCompletionOption`, `HttpVersionPolicy`
* `HttpRequestException`, `SslClientAuthenticationOptions`

### ℹ️ НЕ подменяются (используются стандартные BCL)

* `System.Uri` *(парсер URI, не привязан к HTTP-транспорту)*
* `System.Net.Http.Headers.*` *(парсеры заголовков по RFC, не привязаны к TLS/сокетам)*
* `System.Net.Security.SslPolicyErrors`, `EncryptionPolicy`, `SslProtocols`
* `System.Security.Cryptography.X509Certificates.*`

---

## 🏗 Архитектура

```text
+-----------------------------------+
| Ваш код (System.Curl.Http)        |
+-----------------------------------+
                  │
                  ▼
+-----------------------------------+
| CurlHttpMessageHandler            |
+-----------------------------------+
                  │
                  ▼
+-----------------------------------+      +------------------------+
| HttpRequestMapper                 | ---> | CurlEasySession        |
+-----------------------------------+      +------------------------+
                                                 │ (P/Invoke)
                                                 ▼
+-----------------------------------+      +------------------------+
| LibCurlLoader                     | ---> | libcurl + OpenSSL      |  ---> Интернет / API
| (Распаковка из EmbeddedResource)  |      | (x64 / x86 .dll)       |
+-----------------------------------+      +------------------------+
                                                 │ (Callbacks)
                                                 ▼
+-----------------------------------+      +------------------------+
| HttpResponseParser                | <--- | ParsedHttpResponse     |
+-----------------------------------+      +------------------------+
                  │
                  ▼
+-----------------------------------+
| Возврат ответа в ваш код          |
+-----------------------------------+
```

---

## 📝 Логирование

Встроенный логгер по умолчанию пишет только ошибки (`Error`). Доступные уровни: `None`, `Error`, `Warning`, `Info`, `Trace`.

Для включения детального логирования:

```csharp
using System.Curl.Http.Internal; // Logger, LogLevel

Logger.CurrentLevel = LogLevel.Trace; // Trace — максимальная детализация
Logger.EnableFileLogging();           // файл System.Curl.Http.log рядом с DLL
```

---

## ⚠️ Ограничения текущей версии

| Функция | Статус | Комментарий |
| :--- | :---: | :--- |
| **HTTP/2** | ✅ | Поддерживается через `libcurl` (`CURL_HTTP_VERSION_2TLS`). |
| **HTTP/3 (QUIC)** | ❌ | Нет стабильной сборки `libcurl` с QUIC под Windows 7. |
| **Прокси** | ✅ | HTTP, HTTPS, SOCKS4, SOCKS4a, SOCKS5, SOCKS5h. Pre-proxy (цепочка SOCKS → HTTP), аутентификация (`Basic`, `NTLM`, `Negotiate`, `Bearer`, `AWS SigV4`), обход по списку `NoProxy`, отдельные TLS-настройки для HTTPS-прокси, клиентские сертификаты для прокси. |
| **NoProxyList** | ⚠️ | Не проброшен в `HttpClientHandler` (есть только во внутреннем `CurlHttpMessageHandler`). |
| **Credentials (сервер)** | ✅ | `Credentials` (Basic) и `UseDefaultCredentials` (Negotiate / SPNEGO / Kerberos через SSPI) проброшены в `libcurl`. |
| **Client Certificates (mTLS к серверу)** | ✅ | `SslOptions.ClientCertificates` — экспорт `X509Certificate2` в PKCS#12, передача через `CURLOPT_SSLCERT_BLOB` + `CURLOPT_SSLCERTTYPE = "P12"`. |
| **Стриминг ответа** | ✅ | `HttpCompletionOption.ResponseHeadersRead` Настоящий async-стриминг через `curl_multi_*` |
| **CancelPendingRequests** | ✅ | Отменяет все активные запросы (отслеживание `CancellationTokenSource` на уровне `HttpClient`). Отмена конкретного запроса — через `CancellationToken`. |
| **ServerCertificateCustomValidationCallback** | ⚠️ | Сохраняется для совместимости API, но не подключён к валидации `libcurl` (требует динамического OpenSSL; отложено). |

---

## ⚙️ Требования к нативным библиотекам

Если вы хотите самостоятельно пересобрать нативные компоненты, `libcurl-x64.dll` / `libcurl-x86.dll` должны быть скомпилированы со следующими флагами:

- **libcurl:** 8.15 (x86/x64) — встроенные сборки.
- **Crypto Backend:** OpenSSL 3.x (или совместимым).
- **TLS:** Обязательная поддержка TLS 1.2 и TLS 1.3.
- **HTTP:** Поддержка HTTP/2 через `nghttp2`.
- **Target OS:** Windows 7 SP1 или выше (toolset должен быть настроен на `_WIN32_WINNT = 0x0601` или совместимый).

> 📌 *Сборки, встроенные в данный репозиторий, предварительно проверены и гарантированно работают на Windows 7 SP1 (x86/x64) и Windows 10/11.*

---

## 🤝 Лицензия

Этот проект распространяется под лицензией MIT. См. файл [LICENSE](LICENSE) для подробностей.