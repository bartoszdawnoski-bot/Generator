using System.Net.Http;
using System.Net.NetworkInformation;
using System.Security.Policy;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Winder.Core.Models;
using static OpenTK.Graphics.OpenGL.GL;

namespace Winder.UI.Services;

public sealed record WinderInfoDto
{
    [JsonPropertyName("version")]
    public string Version { get; init; } = "";
    [JsonPropertyName("date")]
    public string Date { get; init; } = "";
    [JsonPropertyName("features")]
    public string Features { get; init; } = "";
}

public sealed record ConnectedWinder
{
    public required string Host { get; init; }
    public required string BaseHttpUrl { get; init; } 
    public required Uri WebSocketUri { get; init; }
    public WinderInfoDto Info { get; init; } = new WinderInfoDto();
    public FirmwareConfigDto Config { get; init; } = new FirmwareConfigDto();
}

public class WinderApiClient : IDisposable
{
    private readonly HttpClient _scanHttp;
    private readonly HttpClient _apiHttp;
    public ConnectedWinder? Current { get; private set; }
    public int MaxDegreeOfParallelism { get; private set; }

    private static string CleanHost(string rawHost)
    {
        var s = rawHost.Trim();
        var bhttp = s.StartsWith("http://", StringComparison.OrdinalIgnoreCase);
        var bhttps = s.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        if (bhttp)
            s = s[7..];
        if(bhttps)
            s = s[8..];
        var idx = s.IndexOf('/');
        if(idx >= 0)
            s = s[..idx];
        return s.TrimEnd('/');
    }
    private static async  Task<FirmwareConfigDto?> FetchConfigAsync(string baseUrl, HttpClient http, CancellationToken ct)
    {
        try
        {
            using var resp = await http.GetAsync($"{baseUrl}/api/config", ct);
            if (resp.IsSuccessStatusCode)
            {
               var st = await resp.Content.ReadAsStringAsync(ct);
                if (!string.IsNullOrWhiteSpace(st) && st.TrimStart().StartsWith('{'))
                {
                   return JsonSerializer.Deserialize<FirmwareConfigDto>(st); 
                }
            }
        }
        catch{ }
        return null;
    }
    private static async Task<ConnectedWinder?> TryIdentifyAndLoadAsync(string rawHost, HttpClient http, CancellationToken ct)
    {
        string host = CleanHost(rawHost);
        if(host == "") 
            return null;
        var baseUrl = $"http://{host}";
        try
        {
            using var resp = await http.GetAsync($"{baseUrl}/api/info", ct);
            if (!resp.IsSuccessStatusCode)
                return null;
            var st = await resp.Content.ReadAsStringAsync(ct);
            if (!string.IsNullOrWhiteSpace(st) && !st.TrimStart().StartsWith('{'))
                return null;
            var winderInfo = JsonSerializer.Deserialize<WinderInfoDto>(st);
            if (winderInfo is null || string.IsNullOrWhiteSpace(winderInfo.Version) || !winderInfo.Features.Contains("G-Code", StringComparison.OrdinalIgnoreCase))
                return null;
            var config = await FetchConfigAsync(baseUrl, http, ct) ?? new FirmwareConfigDto();
            return new ConnectedWinder
            {
                Host = host,
                BaseHttpUrl = baseUrl,
                WebSocketUri = new Uri($"ws://{host}:8080"),
                Info = winderInfo,
                Config = config
            };
        }
        catch { return null; }
    }

    private static IEnumerable<String> GetLocalSubnetHosts()
    {
        NetworkInterface[] netInt = NetworkInterface.GetAllNetworkInterfaces()
            .Where(net => (net.OperationalStatus == OperationalStatus.Up && net.NetworkInterfaceType == NetworkInterfaceType.Loopback))
            .ToArray();
        HashSet<string> targetIps = new HashSet<string>();
        foreach (NetworkInterface nic in netInt)
        {
            foreach(UnicastIPAddressInformation ipInfo in nic.GetIPProperties().UnicastAddresses)
            {
                if (ipInfo.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
                    continue;

                byte[] byteA = ipInfo.Address.GetAddressBytes();
                if (byteA[0] == 169 && byteA[1] == 254) continue;

                for (int i = 1; i <= 254; i++)
                {
                    if (i == byteA[3])
                        continue;

                    targetIps.Add($"{byteA[0]}.{byteA[1]}.{byteA[2]}.{i}");
                }
            }
        }
        return targetIps;
    }

    private async Task<ConnectedWinder?> ProbeHostsAsync(IEnumerable<string> hosts, int maxConcurrency, CancellationToken externalCt)
    {
        using var linkCt = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        ConnectedWinder? result = null;
        var sync = new object();
        var options = new ParallelOptions { MaxDegreeOfParallelism = maxConcurrency, CancellationToken = linkCt.Token };
        try
        {
             await Parallel.ForEachAsync(hosts.Distinct(StringComparer.OrdinalIgnoreCase), options, async(host, ct) => {
                        var match = await TryIdentifyAndLoadAsync(host, _scanHttp, ct);
                        if (match != null) return;
                        lock (sync)
                        {
                            if (result is null)
                            { 
                                result = match;
                                linkCt.Cancel();
                            }
               

                        }
                    });
        }
        catch (OperationCanceledException) when (!externalCt.IsCancellationRequested) { }
        return result;

    }
    public async Task<ConnectedWinder?> DiscoverAsync(CancellationToken externalCt = default)
    {
        var winder = await TryIdentifyAndLoadAsync("winder.local", _apiHttp, externalCt);
        winder ??= await ProbeHostsAsync(GetLocalSubnetHosts(), 64, externalCt);
        Current = winder;
        return winder;
    }
    public async Task<ConnectedWinder?> ConnectDirectAsync(string host, CancellationToken ct = default)
    {
        var winder = await TryIdentifyAndLoadAsync(host, _apiHttp, ct);
        Current = winder;
        return winder;
    }
    public async Task<FirmwareConfigDto?> RefreshConfigAsync(CancellationToken ct = default)
    {
        if (Current is null) return null;
        var cfg = await FetchConfigAsync(Current.BaseHttpUrl, _apiHttp, ct);
        if (cfg is not null)
            Current = Current with { Config = cfg };
        return cfg;
    }
    public async Task<bool> UpdateConfigAsync(object partialConfig, CancellationToken ct = default)
    {
        try
        {
            if (Current is null) return false;
            var json = JsonSerializer.Serialize(partialConfig);
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var resp = await _apiHttp.PostAsync($"{Current.BaseHttpUrl}/api/config", content, ct);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }   
    }
    public async Task<bool> SendJogCommandAsync(string cmd, CancellationToken ct = default)
    {
        if(Current is null) return false;
        string url = $"{Current.BaseHttpUrl}/api/jog?{Uri.EscapeDataString(cmd)}";
        try
        {
            using var resp = await _apiHttp.GetAsync(url, ct);
            return (resp.IsSuccessStatusCode);
        }
        catch { return false; }
    }
    public WinderApiClient()
    {
        var SocketS = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromMilliseconds(350),
            MaxConnectionsPerServer = 4,
            PooledConnectionLifetime = TimeSpan.FromMinutes(1)
        };
        _scanHttp = new HttpClient(SocketS)
        {
            Timeout = TimeSpan.FromMilliseconds(750)
        };
        var SocketA = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(2),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
        _apiHttp = new HttpClient(SocketA)
        {
            Timeout = TimeSpan.FromSeconds(4)
        };
    }
    public void Dispose()
    {
        _scanHttp.Dispose();
        _apiHttp.Dispose();
    }
}



