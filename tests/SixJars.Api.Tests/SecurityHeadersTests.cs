using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using SixJars.Api.Infrastructure;
using SixJars.Tests.Shared;
using Xunit;

namespace SixJars.Api.Tests;

/// <summary>
/// 安全回應標頭（2026-12-12 安全檢查 M1）：所有回應都帶；同意頁維持自己更嚴格的 CSP；HSTS 只在正式環境。
/// </summary>
public class SecurityHeadersTests(PostgresFixture postgres)
{
    private static readonly WebApplicationFactoryClientOptions ClientOptions = new() { BaseAddress = new Uri("https://localhost") };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spa_index_has_security_headers_and_strict_csp()
    {
        await using var factory = new ApiFactory(
            await postgres.CreateConnectionStringAsync(Ct), settings: new Dictionary<string, string> { ["webroot"] = SpaWebRoot.Create() });

        var response = await factory.CreateClient(ClientOptions).GetAsync("/books/x/transactions", Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        ShouldHaveBaselineHeaders(response);
        var csp = Header(response, "Content-Security-Policy");
        csp.Should().Contain("default-src 'self'")
            .And.Contain("script-src 'self';", "不允許 inline script：前端因此關掉 critical CSS inlining（它會插入 inline script）")
            .And.Contain("frame-ancestors 'none'")
            .And.Contain("object-src 'none'")
            .And.Contain("font-src 'self' https://fonts.gstatic.com");
        csp.Should().NotContain("unsafe-eval");
    }

    [Fact]
    public async Task Api_error_responses_also_have_security_headers()
    {
        await using var factory = await ApiFactory.CreateAsync(postgres, Ct);

        var response = await factory.CreateClient(ClientOptions).GetAsync("/api/me", Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        ShouldHaveBaselineHeaders(response);
        Header(response, "Content-Security-Policy").Should().Contain("frame-ancestors 'none'");
    }

    /// <summary>同意頁自己設的 CSP（default-src 'none'）比 SPA 的嚴格，不能被全站預設值蓋掉。</summary>
    [Fact]
    public async Task Consent_page_keeps_its_own_csp()
    {
        await using var factory = await ApiFactory.CreateAsync(postgres, Ct);

        var response = await factory.CreateClient(ClientOptions).GetAsync("/oauth/authorize", Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        Header(response, "Content-Security-Policy").Should().StartWith("default-src 'none'");
        ShouldHaveBaselineHeaders(response);
    }

    [Fact]
    public async Task Development_does_not_send_hsts()
    {
        await using var factory = await ApiFactory.CreateAsync(postgres, Ct);

        var response = await factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://sixjars.test") })
            .GetAsync("/nope", Ct);

        response.Headers.Contains("Strict-Transport-Security").Should().BeFalse();
    }

    /// <summary>
    /// 正式環境要送 HSTS（一年）。HSTS middleware 會略過 localhost，所以用別的 host；KMS 換成假的，不連 Google。
    /// </summary>
    [Fact]
    public async Task Production_sends_hsts_for_one_year()
    {
        await using var factory = new ApiFactory(
            await postgres.CreateConnectionStringAsync(Ct),
            testServices: services => services.AddSingleton<IKmsCipher>(new FakeKmsCipher()),
            useTestAuthentication: false,
            settings: new Dictionary<string, string>
            {
                ["environment"] = "Production",
                ["Authentication:Google:ClientId"] = "dummy-client-id",
                ["Authentication:Google:ClientSecret"] = "dummy-client-secret",
                ["DataProtection:KmsKeyName"] = FakeKmsCipher.KeyName,
            });

        var response = await factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://sixjars.test") })
            .GetAsync("/nope", Ct);

        Header(response, "Strict-Transport-Security").Should().Be("max-age=31536000");
        ShouldHaveBaselineHeaders(response);
    }

    private static void ShouldHaveBaselineHeaders(HttpResponseMessage response)
    {
        Header(response, "X-Content-Type-Options").Should().Be("nosniff");
        Header(response, "X-Frame-Options").Should().Be("DENY");
        Header(response, "Referrer-Policy").Should().Be("strict-origin-when-cross-origin");
        Header(response, "Permissions-Policy").Should().Contain("camera=()").And.Contain("geolocation=()");
        Header(response, "Cross-Origin-Opener-Policy").Should().Be("same-origin");
    }

    private static string Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? string.Join(",", values)
        : response.Content.Headers.TryGetValues(name, out var contentValues) ? string.Join(",", contentValues)
        : throw new Xunit.Sdk.XunitException($"回應沒有 {name} 標頭");
}
