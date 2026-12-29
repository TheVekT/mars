using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Mars.UI.Models;

namespace Mars.UI.Services;

public interface IMarsApiClient
{
    Task<bool> AuthenticateAsync(string ip, string port, string token, CancellationToken cancellationToken = default);
    Task<List<HttpModuleSchema>> GetSchemaAsync(string ip, string port, string token, CancellationToken cancellationToken = default);
    Task<List<WsModuleSchema>> GetWsSchemaAsync(string ip, string port, string token, CancellationToken cancellationToken = default);
    Task<string> FetchTextAsync(string ip, string port, string token, string endpoint, CancellationToken cancellationToken = default);
    Task<string> PostJsonAsync(string ip, string port, string token, string endpoint, string jsonContent, CancellationToken cancellationToken = default);
}
