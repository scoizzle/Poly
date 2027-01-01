namespace Poly.Extensions.Http;

/// <summary>
/// The log-level <c>appsettings.json</c> emitted beside a generated host's <c>Program.cs</c> (#1941).
/// Configuration only: there is no <c>AddFilter</c> in code, so environment variables and the command
/// line still override these levels.
/// </summary>
public static class HostAppSettings {
    /// <summary>The emitted file name, beside the generated host's <c>Program.cs</c>.</summary>
    public const string FileName = "appsettings.json";

    /// <summary>The ASP.NET template levels plus EF command logging at Warning.</summary>
    public static string TemplateLogLevels => """
        {
          "Logging": {
            "LogLevel": {
              "Default": "Information",
              "Microsoft.AspNetCore": "Warning",
              "Microsoft.EntityFrameworkCore.Database.Command": "Warning"
            }
          }
        }

        """;

    /// <summary>
    /// The template log levels, plus the deploy-config JwtBearer placeholders when generated host
    /// authentication is wired (#1504 D6). No secrets are emitted.
    /// </summary>
    public static string For(bool includeAuthenticationSection) => includeAuthenticationSection
        ? """
        {
          "Logging": {
            "LogLevel": {
              "Default": "Information",
              "Microsoft.AspNetCore": "Warning",
              "Microsoft.EntityFrameworkCore.Database.Command": "Warning"
            }
          },
          "Authentication": {
            "JwtBearer": {
              "Authority": "",
              "Audience": "",
              "Issuer": ""
            }
          }
        }

        """
        : TemplateLogLevels;
}
