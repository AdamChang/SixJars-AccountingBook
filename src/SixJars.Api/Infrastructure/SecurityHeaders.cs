namespace SixJars.Api.Infrastructure;

/// <summary>
/// 全站的安全回應標頭（2026-12-12 安全檢查 M1）：防 clickjacking、MIME sniffing，並以 CSP 當 XSS 的第二道防線；正式環境另送 HSTS。
/// </summary>
/// <remarks>
/// <para>
/// 在 <c>Response.OnStarting</c> 才寫入，而不是進 middleware 時就寫：<c>UseExceptionHandler</c> 處理例外時會清掉已設定的標頭，
/// 而且同意頁（<c>ConsentPage</c>）會在 endpoint 裡設自己更嚴格的 CSP，送出前才看得到它有沒有設。
/// </para>
/// <para>CSP 的取捨：</para>
/// <list type="bullet">
/// <item><c>script-src 'self'</c>：不允許任何 inline script。Angular 的 critical CSS inlining 會在 index.html 插入一段 inline script
/// （把 styles.css 從 media="print" 切回來），所以 <c>angular.json</c> 關掉了 <c>inlineCritical</c>，否則整個 app 會沒有樣式。</item>
/// <item><c>style-src 'unsafe-inline'</c>：Angular 執行期以 &lt;style&gt; 注入元件樣式，build 時也把 Google Fonts 的 CSS inline 進 index.html；
/// 要拿掉得改用 nonce（每個請求動態產生 index.html），對這個規模不划算。CSS 注入的風險遠低於 script。</item>
/// <item>字型檔來自 fonts.gstatic.com；fonts.googleapis.com 留在 style-src，是 build 時下載字型 CSS 失敗、退回 &lt;link&gt; 時的後路。</item>
/// <item><c>form-action 'self'</c> 只套用在 SPA 與 API；同意頁送出後要轉址到 claude.ai，所以它用自己的 CSP、刻意不設 form-action。</item>
/// </list>
/// </remarks>
internal static class SecurityHeaders
{
    public const string ContentSecurityPolicy =
        "default-src 'self'; script-src 'self'; " +
        "style-src 'self' 'unsafe-inline' https://fonts.googleapis.com; " +
        "font-src 'self' https://fonts.gstatic.com; img-src 'self' data:; " +
        "connect-src 'self'; worker-src 'self'; manifest-src 'self'; " +
        "object-src 'none'; base-uri 'self'; frame-ancestors 'none'; form-action 'self'";

    /// <summary>HSTS 一年。不加 includeSubDomains／preload：服務掛在 Cloud Run 的 *.run.app 底下，沒有自己的網域可以 preload。</summary>
    public static IServiceCollection AddSixJarsSecurityHeaders(this IServiceCollection services) =>
        services.AddHsts(o => o.MaxAge = TimeSpan.FromDays(365));

    /// <summary>
    /// 必須接在 <c>UseForwardedHeaders</c> 之後：HSTS 只對 https 請求送出，Cloud Run 上要先還原 <c>X-Forwarded-Proto</c> 才知道是 https。
    /// Development 不送 HSTS（瀏覽器會記住，localhost 的其他專案也會被強制 https）。
    /// </summary>
    public static WebApplication UseSixJarsSecurityHeaders(this WebApplication app)
    {
        if (!app.Environment.IsDevelopment())
        {
            app.UseHsts();
        }

        app.Use((context, next) =>
        {
            context.Response.OnStarting(() =>
            {
                var headers = context.Response.Headers;
                headers.XContentTypeOptions = "nosniff";
                // 舊瀏覽器不認得 CSP 的 frame-ancestors，一起送。
                headers.XFrameOptions = "DENY";
                headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
                headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=(), usb=()";
                // 登入是整頁轉址到 Google，不用 popup，所以可以完全隔離 opener。
                headers["Cross-Origin-Opener-Policy"] = "same-origin";
                if (!headers.ContainsKey("Content-Security-Policy"))
                {
                    headers.ContentSecurityPolicy = ContentSecurityPolicy;
                }

                return Task.CompletedTask;
            });
            return next(context);
        });
        return app;
    }
}
