// No ATAS dependency. Plain HTTP GET of /v1/levels; called only from the background fetch thread.
using System;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;

namespace TT.Atas.Core
{
    public sealed class HttpLevelsTransport : IDisposable
    {
        private readonly HttpClient _http;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private volatile string _baseUrl;
        private readonly string _underlying;

        public HttpLevelsTransport(string baseUrl, string underlying = null)
        {
            _baseUrl = baseUrl;
            _underlying = underlying == null ? null : OptionFamily.For(underlying).Underlying;
            var handler = new SocketsHttpHandler
            {
                ConnectTimeout = TimeSpan.FromSeconds(6),
                // A hosted engine is reached like any other site (system proxy included); a local one never is.
                UseProxy = true,
                Proxy = new LoopbackBypassProxy(),
                UseCookies = false,
                AllowAutoRedirect = false,
            };
            _http = new HttpClient(handler, true)
            {
                Timeout = TimeSpan.FromSeconds(15),
                MaxResponseContentBufferSize = 16 * 1024 * 1024,
            };
        }

        public string BaseUrl { get { return _baseUrl; } set { _baseUrl = value; } }

        /// <summary>Licence token and machine code sent with every request; the engine verifies them.</summary>
        public volatile string LicenseToken = "";
        public volatile string MachineCode = "";

        /// <summary>
        /// Blocking GET. Throws ServiceResponseException for a non-2xx answer or a bad address, anything
        /// else (connection refused, timeout, cancelled) means "unreachable".
        /// </summary>
        public string Get(string day, long after)
        {
            return GetPath("/v1/levels?day=" + Uri.EscapeDataString(day)
                + "&after=" + after.ToString(CultureInfo.InvariantCulture));
        }

        public string GetOvernight(string day, long after)
        {
            return GetPath("/v1/overnight?day=" + Uri.EscapeDataString(day)
                + "&after=" + after.ToString(CultureInfo.InvariantCulture));
        }

        public string GetPremarket(string day)
        {
            return GetPath("/v1/premarket?day=" + Uri.EscapeDataString(day));
        }

        private string GetPath(string path)
        {
            string root = (_baseUrl ?? "").Trim().TrimEnd('/');
            if (!Uri.TryCreate(root, UriKind.Absolute, out Uri baseUri)
                || (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
                throw new ServiceResponseException("引擎地址无效");
            string url = root + path;
            if (_underlying != null) url += "&underlying=" + Uri.EscapeDataString(_underlying);
            using (var request = new HttpRequestMessage(HttpMethod.Get, url))
            {
                string token = LicenseToken;
                if (!string.IsNullOrEmpty(token)) request.Headers.TryAddWithoutValidation("X-CR-License", token);
                if (!string.IsNullOrEmpty(MachineCode)) request.Headers.TryAddWithoutValidation("X-CR-Machine", MachineCode);
                return Send(request);
            }
        }

        private string Send(HttpRequestMessage request)
        {
            using (HttpResponseMessage response = _http.Send(request, HttpCompletionOption.ResponseContentRead, _cts.Token))
            {
                if ((int)response.StatusCode == 401 || (int)response.StatusCode == 403)
                    throw new ServiceResponseException("引擎拒绝了许可");
                if (!response.IsSuccessStatusCode)
                    throw new ServiceResponseException("HTTP " + ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
                using (Stream stream = response.Content.ReadAsStream(_cts.Token))
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                    return reader.ReadToEnd();
            }
        }

        private sealed class LoopbackBypassProxy : System.Net.IWebProxy
        {
            private readonly System.Net.IWebProxy _system = HttpClient.DefaultProxy;
            public System.Net.ICredentials Credentials { get { return _system.Credentials; } set { } }
            public Uri GetProxy(Uri destination) { return _system.GetProxy(destination); }
            public bool IsBypassed(Uri host) { return host.IsLoopback || _system.IsBypassed(host); }
        }

        public void Dispose()
        {
            try { _cts.Cancel(); } catch (Exception) { }
            try { _http.Dispose(); } catch (Exception) { }
            try { _cts.Dispose(); } catch (Exception) { }
        }
    }
}
