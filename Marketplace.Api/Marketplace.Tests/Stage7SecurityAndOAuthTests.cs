using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Marketplace.Api.Services;
using Marketplace.Application.Background;
using Marketplace.Application.DTOs;
using Marketplace.Application.DTOs.Auth;
using Marketplace.Domain.Entities;
using Marketplace.Infrastructure.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Marketplace.Tests;

public class Stage7SecurityAndOAuthTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;

    public Stage7SecurityAndOAuthTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task GoogleLogin_RedirectsToGoogleWithPkceAndState()
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        var response = await client.GetAsync("/auth/google/login");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location?.ToString() ?? "";
        Assert.Contains("accounts.google.com", location);
        Assert.Contains("code_challenge=", location);
        Assert.Contains("state=", location);
    }

    [Fact]
    public async Task GoogleCallback_WithoutCorrelationCookie_RedirectsToErrorAndReturns400()
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = true
        });

        var response = await client.GetAsync("/auth/google/callback?code=fake&state=fake");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task GoogleComplete_WithoutExternalCookie_Returns400()
    {
        using var client = _factory.CreateClient();

        var response = await client.GetAsync("/auth/google/complete");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task AuthService_GoogleLogin_CreatesBuyer_ReusesExisting_AndRejectsEmailConflict()
    {
        using var scope = _factory.Services.CreateScope();
        var authService = scope.ServiceProvider.GetRequiredService<AuthService>();
        var db = scope.ServiceProvider.GetRequiredService<MarketplaceDbContext>();

        var googleId = $"sub-{Guid.NewGuid():N}";
        var googleEmail = $"google-{Guid.NewGuid():N}@gmail.com";

        // 1. Новий Google-користувач -> створюється з роллю Buyer та непорожнім PasswordHash
        var first = await authService.LoginWithGoogleAsync(googleId, googleEmail, true, "Olena");
        Assert.Equal(GoogleLoginStatus.Success, first.Status);
        Assert.NotNull(first.Auth);
        Assert.Equal("Buyer", first.Auth!.Role);

        var createdUser = db.Users.Single(u => u.Email == googleEmail);
        var originalHash = createdUser.PasswordHash;
        Assert.False(string.IsNullOrWhiteSpace(originalHash));

        // 2. Повторний вхід -> повертає того самого користувача і не перезаписує PasswordHash
        var second = await authService.LoginWithGoogleAsync(googleId, googleEmail, true, "Olena");
        Assert.Equal(GoogleLoginStatus.Success, second.Status);
        Assert.Equal(first.Auth.Id, second.Auth!.Id);
        Assert.Equal(originalHash, db.Users.Single(u => u.Id == createdUser.Id).PasswordHash);

        // 3. Збіг email без GoogleId -> 409 Conflict
        var localEmail = $"local-{Guid.NewGuid():N}@example.com";
        var hasher = new PasswordHasher<User>();
        var localUser = new User { Name = "Local", Email = localEmail, Role = "Buyer" };
        localUser.PasswordHash = hasher.HashPassword(localUser, "Password123!");
        db.Users.Add(localUser);
        await db.SaveChangesAsync();

        var conflict = await authService.LoginWithGoogleAsync($"sub-{Guid.NewGuid():N}", localEmail, true, "Local");
        Assert.Equal(GoogleLoginStatus.EmailConflict, conflict.Status);
    }

    [Fact]
    public async Task Register_WithExtraRoleField_Returns400_MassAssignmentBlocked()
    {
        using var client = _factory.CreateClient();

        using var content = new StringContent(
            $$"""{"name":"Hacker","email":"hack-{{Guid.NewGuid():N}}@example.com","password":"Password123!","role":"Admin"}""",
            Encoding.UTF8,
            "application/json");

        var response = await client.PostAsync("/api/auth/register", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task UploadImage_WithInvalidMagicBytes_Returns400()
    {
        using var client = _factory.CreateClient();

        var registerResponse = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest
        {
            Name = "Seller",
            Email = $"seller-{Guid.NewGuid():N}@example.com",
            Password = "Password123!"
        });
        registerResponse.EnsureSuccessStatusCode();
        var auth = await registerResponse.Content.ReadFromJsonAsync<AuthResponse>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth!.Token);

        int listingId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MarketplaceDbContext>();
            var category = new Category { Name = $"ImgCat-{Guid.NewGuid():N}" };
            db.Categories.Add(category);
            await db.SaveChangesAsync();

            var listing = new Listing
            {
                Title = "Phone",
                CategoryId = category.Id,
                SellerId = auth.Id,
                Price = 100
            };
            db.Listings.Add(listing);
            await db.SaveChangesAsync();
            listingId = listing.Id;
        }

        using var form = new MultipartFormDataContent();
        using var fakeImage = new ByteArrayContent(Encoding.UTF8.GetBytes("not-a-real-jpeg-file"));
        fakeImage.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        form.Add(fakeImage, "file", "fake.jpg");

        var uploadResponse = await client.PostAsync($"/api/listings/{listingId}/images", form);

        Assert.Equal(HttpStatusCode.BadRequest, uploadResponse.StatusCode);
    }

    [Fact]
    public async Task AiSupportJobError_DoesNotLeakInternalDetails()
    {
        using var client = _factory.CreateClient();

        var register = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest
        {
            Name = "JobUser",
            Email = $"job-{Guid.NewGuid():N}@example.com",
            Password = "Password123!"
        });
        var auth = await register.Content.ReadFromJsonAsync<AuthResponse>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth!.Token);

        var askResponse = await client.PostAsJsonAsync("/api/support/ai/ask", new { Question = "Привіт" });
        var queued = await askResponse.Content.ReadFromJsonAsync<QueuedJobResponse>();

        JobStatusDto? job = null;
        for (var i = 0; i < 20; i++)
        {
            job = await client.GetFromJsonAsync<JobStatusDto>($"/api/jobs/{queued!.JobId}");
            if (job?.Status == "failed") break;
            await Task.Delay(50);
        }

        Assert.NotNull(job);
        Assert.Equal("failed", job!.Status);
        Assert.DoesNotContain("ApiKey", job.Error ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("BaseUrl", job.Error ?? "", StringComparison.OrdinalIgnoreCase);
    }
}