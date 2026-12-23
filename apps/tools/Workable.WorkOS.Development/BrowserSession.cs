using System.Text.Json;

namespace Workable.Development;

// One session per opaque cookie. Serialize refresh with logout so a rotated grant cannot outlive logout.
internal sealed class BrowserSession
{
    private readonly SemaphoreSlim gate=new(1,1);
    private string? access, refresh;
    private DateTimeOffset expires;
    private readonly string resource;
    internal BrowserSession(JsonElement data, string resource)
    {
        this.resource=resource;
        Update(data);
    }

    // Diagnostic assertion only. The API still verifies the signature, audience and authorization.
    internal bool HasExpectedAudience() => access != null &&
        new Microsoft.IdentityModel.JsonWebTokens.JsonWebToken(access).Audiences.SequenceEqual([resource]);

    private void Update(JsonElement data)
    {
        var value=data.GetProperty("access_token").GetString();
        if (string.IsNullOrWhiteSpace(value)) throw new InvalidDataException();
        if(data.TryGetProperty("refresh_token",out var replacement) && replacement.ValueKind==JsonValueKind.String)
            refresh=replacement.GetString();
        expires=DateTimeOffset.UtcNow.AddSeconds(data.TryGetProperty("expires_in",out var ttl)?ttl.GetInt32():1800);
        access=value;
    }

    internal async Task<string?> Use(HttpClient http,string issuer,string client,string secret,bool logout,CancellationToken token,bool forceRefresh=false)
    {
        await gate.WaitAsync(token);
        try
        {
            if(logout) access=null;
            else if(!forceRefresh && expires>DateTimeOffset.UtcNow.AddSeconds(refresh==null?0:15)) return access;
            if(refresh==null) return null;
            var fields=new Dictionary<string,string>{{"client_id",client},{"client_secret",secret}};
            if(logout)
            {
                fields["token"]=refresh;
                fields["token_type_hint"]="refresh_token";
            }
            else
            {
                fields["grant_type"]="refresh_token";
                fields["refresh_token"]=refresh;
                fields["resource"]=resource;
            }
            using var body=new FormUrlEncodedContent(fields);
            using var response=await http.PostAsync(issuer+(logout?"/oauth2/revoke":"/oauth2/token"),body,token);
            if(logout)
            {
                refresh=null;
                response.EnsureSuccessStatusCode();
                return null;
            }
            if(!response.IsSuccessStatusCode){access=refresh=null;return null;}
            Update(await response.Content.ReadFromJsonAsync<JsonElement>(token));
            return access;
        }
        finally{gate.Release();}
    }
}
