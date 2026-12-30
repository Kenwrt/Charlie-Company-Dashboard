using System.Net;

namespace CharleyCompany.Dashboard.Web.Services;

internal static class CentralCommandBrand
{
    private const string Name = "Central Command";
    public const string TextHeading = Name + " | Charlie Company Ventures";

    public static string Subject(string title) => $"{Name} | {title}";

    public static string Text(string body) => $"{TextHeading}{Environment.NewLine}{Environment.NewLine}{body}";

    // Shared by browser report previews and mail clients, without remote fonts or tracking images.
    // Callers supply a trusted HTML fragment with all dynamic data already encoded.
    public static string Panel(string content) => $$"""
        <div style="max-width:1100px;margin:0 auto;background:#1a1a18;color:#f2efe8;font-family:Inter,Arial,sans-serif;line-height:1.5;border:1px solid #2e2c28">
          <div style="padding:18px 24px;background:#0f0f0e;border-bottom:3px solid #b8873a">
            <div style="font:600 12px/1.4 'JetBrains Mono',Consolas,monospace;letter-spacing:2px;color:#d2ae63">CHARLIE COMPANY VENTURES</div>
            <div style="font:normal 32px/1.15 Anton,Impact,'Arial Black',sans-serif;text-transform:uppercase;margin-top:6px;color:#f2efe8">{{Name}}</div>
          </div>
          <div style="padding:20px;overflow-x:auto">{{content}}</div>
        </div>
        """;

    public static string Email(string panel) => $$"""
        <!doctype html>
        <html lang="en"><body style="margin:0;padding:16px 8px;background:#0f0f0e;color:#f2efe8">{{panel}}</body></html>
        """;

    public static string Notification(string title, string text) =>
        Panel($"<h2 style='color:#d2ae63;margin-top:0'>{WebUtility.HtmlEncode(title)}</h2>" +
              $"<p>{WebUtility.HtmlEncode(text).ReplaceLineEndings("<br>")}</p>");
}
