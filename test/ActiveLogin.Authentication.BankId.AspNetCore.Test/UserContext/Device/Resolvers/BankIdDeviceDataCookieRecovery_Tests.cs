#nullable enable
using System;

using ActiveLogin.Authentication.BankId.Api.Models;
using ActiveLogin.Authentication.BankId.AspNetCore.DataProtection;
using ActiveLogin.Authentication.BankId.AspNetCore.UserContext.Device;
using ActiveLogin.Authentication.BankId.AspNetCore.UserContext.Device.Resolvers;
using ActiveLogin.Authentication.BankId.AspNetCore.UserContext.Device.State;
using ActiveLogin.Authentication.BankId.Core.UserContext.Device;

using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;

using Moq;

using Xunit;

namespace ActiveLogin.Authentication.BankId.AspNetCore.Test.UserContext.Device.Resolvers;

public class BankIdDeviceDataCookieRecovery_Tests
{
    private const string CookieName = BankIdConstants.DefaultDeviceDataCookieName;

    /// <summary>
    /// Verify that the resolver registered in DI replaces an unreadable cookie.
    /// </summary>
    [Fact]
    public void RegisteredResolver_RecoversUnreadableCookie()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.UserAgent = "test user agent";
        context.Request.Headers.Referer = "https://example.se/";
        context.Request.Headers.Cookie = $"{CookieName}=invalid-cookie-value";
        var protector = new BankIdDeviceDataProtector(new EphemeralDataProtectionProvider());
        var services = new ServiceCollection();
        services.AddDefaultDeviceData();
        services.AddSingleton<IHttpContextAccessor>(new HttpContextAccessor { HttpContext = context });
        services.AddSingleton<IBankIdDeviceDataProtector>(protector);
        using var provider = services.BuildServiceProvider();

        var resolver = provider.GetRequiredService<IBankIdEndUserDeviceDataResolver>();
        var data = Assert.IsType<DeviceDataWeb>(resolver.GetDeviceData());

        Assert.True(Guid.TryParse(data.DeviceIdentifier, out _));
        Assert.Equal(1, context.Response.Headers.SetCookie.Count);
    }

    /// <summary>
    /// Invalid cookies and cookies protected with a lost key are replaced and reused on the next request.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnreadableCookie_IsReplacedAndReused(bool useLostKey)
    {
        var protector = new BankIdDeviceDataProtector(new EphemeralDataProtectionProvider());
        var oldProtector = new BankIdDeviceDataProtector(new EphemeralDataProtectionProvider());
        var oldIdentifier = Guid.NewGuid().ToString();
        var oldValue = useLostKey ? oldProtector.Protect(new DeviceDataState(oldIdentifier)) : "invalid-cookie-value";
        var context = CreateContext($"{CookieName}={oldValue}");
        var resolver = CreateResolver(context, protector);

        var data = Assert.IsType<DeviceDataWeb>(resolver.GetDeviceData());

        Assert.True(Guid.TryParse(data.DeviceIdentifier, out _));
        Assert.NotEqual(oldIdentifier, data.DeviceIdentifier);
        Assert.Equal(1, context.Response.Headers.SetCookie.Count);
        var setCookie = Assert.IsType<string>(context.Response.Headers.SetCookie[0]);
        Assert.StartsWith($"{CookieName}=", setCookie);
        var cookiePair = setCookie.Split(';')[0];
        var newValue = cookiePair.Substring(CookieName.Length + 1);
        Assert.Equal(data.DeviceIdentifier, protector.Unprotect(newValue).DeviceIdentifier);

        var nextContext = CreateContext(cookiePair);
        var nextData = Assert.IsType<DeviceDataWeb>(CreateResolver(nextContext, protector).GetDeviceData());
        Assert.Equal(data.DeviceIdentifier, nextData.DeviceIdentifier);
        Assert.Equal(0, nextContext.Response.Headers.SetCookie.Count);
    }

    /// <summary>
    /// Recover from protected state with an unsupported format version or truncated contents.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnreadableSerializedState_IsReplaced(bool truncated)
    {
        var provider = new EphemeralDataProtectionProvider();
        var protector = new BankIdDeviceDataProtector(provider);
        var dataProtector = provider.CreateProtector(typeof(DeviceDataState).FullName!, "v2");
        var serializedState = truncated ? new byte[] { 11, 0, 0, 0 } : new byte[] { 0, 0, 0, 0 };
        var protectedValue = WebEncoders.Base64UrlEncode(dataProtector.Protect(serializedState));
        Assert.Equal(serializedState, dataProtector.Unprotect(WebEncoders.Base64UrlDecode(protectedValue)));
        var context = CreateContext($"{CookieName}={protectedValue}");

        var data = Assert.IsType<DeviceDataWeb>(CreateResolver(context, protector).GetDeviceData());

        Assert.True(Guid.TryParse(data.DeviceIdentifier, out _));
        Assert.Equal(1, context.Response.Headers.SetCookie.Count);
        var setCookie = Assert.IsType<string>(context.Response.Headers.SetCookie[0]);
        Assert.StartsWith($"{CookieName}=", setCookie);
        var cookiePair = setCookie.Split(';')[0];
        Assert.Equal(data.DeviceIdentifier, protector.Unprotect(cookiePair.Substring(CookieName.Length + 1)).DeviceIdentifier);
    }

    /// <summary>
    /// Replace tampered cookies using the configured name, path and security settings.
    /// </summary>
    [Fact]
    public void TamperedCookie_IsReplacedUsingConfiguredCookieOptions()
    {
        const string customName = "custom-device-data";
        var protector = new BankIdDeviceDataProtector(new EphemeralDataProtectionProvider());
        var value = protector.Protect(new DeviceDataState(Guid.NewGuid().ToString()));
        var index = value.Length / 2;
        var tampered = value.Substring(0, index) + (value[index] == 'A' ? 'B' : 'A') + value.Substring(index + 1);
        var context = CreateContext($"{customName}={tampered}");
        var resolver = CreateResolver(context, protector);
        resolver.DeviceDataCookie.Name = customName;
        resolver.DeviceDataCookie.Path = "/bankid";
        resolver.DeviceDataCookie.SecurePolicy = CookieSecurePolicy.Always;

        var data = Assert.IsType<DeviceDataWeb>(resolver.GetDeviceData());

        Assert.Equal(1, context.Response.Headers.SetCookie.Count);
        var setCookie = Assert.IsType<string>(context.Response.Headers.SetCookie[0]);
        Assert.StartsWith($"{customName}=", setCookie);
        Assert.Contains("path=/bankid", setCookie);
        Assert.Contains("secure", setCookie);
        Assert.Contains("httponly", setCookie);
        var cookiePair = setCookie.Split(';')[0];
        Assert.Equal(data.DeviceIdentifier, protector.Unprotect(cookiePair.Substring(customName.Length + 1)).DeviceIdentifier);
    }

    /// <summary>
    /// Create a protected identifier when no device cookie is present.
    /// </summary>
    [Fact]
    public void MissingCookie_CreatesDeviceIdentifier()
    {
        var protector = new BankIdDeviceDataProtector(new EphemeralDataProtectionProvider());
        var context = CreateContext(null);

        var data = Assert.IsType<DeviceDataWeb>(CreateResolver(context, protector).GetDeviceData());

        Assert.Equal(1, context.Response.Headers.SetCookie.Count);
        var setCookie = Assert.IsType<string>(context.Response.Headers.SetCookie[0]);
        var cookiePair = setCookie.Split(';')[0];
        Assert.True(Guid.TryParse(data.DeviceIdentifier, out _));
        Assert.Equal(data.DeviceIdentifier, protector.Unprotect(cookiePair.Substring(CookieName.Length + 1)).DeviceIdentifier);
    }

    /// <summary>
    /// Propagate unexpected errors while reading the existing cookie without creating a replacement.
    /// </summary>
    [Fact]
    public void UnexpectedUnprotectError_IsNotRecovered()
    {
        var protector = new Mock<IBankIdDeviceDataProtector>();
        protector.Setup(x => x.Unprotect(It.IsAny<string>())).Throws(new InvalidOperationException("unexpected"));
        var context = CreateContext($"{CookieName}=value");

        var exception = Assert.Throws<InvalidOperationException>(() => CreateResolver(context, protector.Object).GetDeviceData());

        Assert.Equal("unexpected", exception.Message);
        Assert.Equal(0, context.Response.Headers.SetCookie.Count);
        protector.Verify(x => x.Protect(It.IsAny<DeviceDataState>()), Times.Never);
    }

    /// <summary>
    /// Propagate errors while protecting a replacement cookie after recovery begins.
    /// </summary>
    [Fact]
    public void ProtectError_IsNotRecovered()
    {
        var protector = new Mock<IBankIdDeviceDataProtector>();
        protector.Setup(x => x.Unprotect(It.IsAny<string>())).Throws(new BankIdDeviceDataUnprotectException());
        protector.Setup(x => x.Protect(It.IsAny<DeviceDataState>())).Throws(new InvalidOperationException("protect failed"));
        var context = CreateContext($"{CookieName}=value");

        var exception = Assert.Throws<InvalidOperationException>(() => CreateResolver(context, protector.Object).GetDeviceData());

        Assert.Equal("protect failed", exception.Message);
        Assert.Equal(0, context.Response.Headers.SetCookie.Count);
    }

    /// <summary>
    /// Ensure unreadable non-device state still throws instead of triggering device-cookie recovery.
    /// </summary>
    [Fact]
    public void UnreadableOtherProtectedState_StillThrows()
    {
        var protector = new BankIdUiOrderRefProtector(new EphemeralDataProtectionProvider());

        var exception = Assert.Throws<Exception>(() => protector.Unprotect("invalid-value"));

        Assert.IsNotType<BankIdDeviceDataUnprotectException>(exception);
    }

    private static DefaultHttpContext CreateContext(string? cookie)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.UserAgent = "test user agent";
        context.Request.Headers.Referer = "https://example.se/";
        if (cookie != null)
        {
            context.Request.Headers.Cookie = cookie;
        }

        return context;
    }

    private static BankIdDefaultEndUserWebDeviceDataResolver CreateResolver(
        HttpContext context,
        IBankIdDeviceDataProtector protector)
    {
        return new BankIdDefaultEndUserWebDeviceDataResolver(
            new HttpContextAccessor { HttpContext = context },
            protector);
    }
}
