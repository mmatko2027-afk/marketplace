using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Marketplace.Application.DTOs;
using Marketplace.Application.DTOs.Auth;
using Marketplace.Domain.Entities;
using Marketplace.Infrastructure.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Marketplace.Tests;

public class Stage6SecurityTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;

    public Stage6SecurityTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Rbac_Returns401WithoutToken_403ForBuyer_And201ForAdmin()
    {
        using var client = _factory.CreateClient();

        // 1. Без токена -> 401 Unauthorized
        var unauthenticated = await client.PostAsJsonAsync(
            "/api/categories",
            new CreateCategoryDto { Name = $"Cat-{Guid.NewGuid():N}" });
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);

        // 2. Звичайний користувач (Buyer) -> 403 Forbidden
        var buyer = await RegisterAsync(client, "Buyer");
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", buyer.Token);

        var forbidden = await client.PostAsJsonAsync(
            "/api/categories",
            new CreateCategoryDto { Name = $"Cat-{Guid.NewGuid():N}" });
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        // 3. Адміністратор (Admin) -> 201 Created
        var adminToken = await CreateAdminAndLoginAsync(client);
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", adminToken);

        var allowed = await client.PostAsJsonAsync(
            "/api/categories",
            new CreateCategoryDto { Name = $"Cat-{Guid.NewGuid():N}" });
        Assert.Equal(HttpStatusCode.Created, allowed.StatusCode);
    }

    [Fact]
    public async Task Ownership_Returns403ForOtherUser_And204ForOwner()
    {
        using var client = _factory.CreateClient();
        var owner = await RegisterAsync(client, "Owner");
        var otherUser = await RegisterAsync(client, "Other");

        int categoryId;
        int listingId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MarketplaceDbContext>();
            var category = new Category { Name = $"SecCat-{Guid.NewGuid():N}" };
            db.Categories.Add(category);
            await db.SaveChangesAsync();

            var listing = new Listing
            {
                Title = "Owner phone",
                CategoryId = category.Id,
                SellerId = owner.Id,
                Price = 500
            };
            db.Listings.Add(listing);
            await db.SaveChangesAsync();

            categoryId = category.Id;
            listingId = listing.Id;
        }

        var dto = new CreateListingDto
        {
            Title = "Updated title",
            Description = "Updated description",
            Price = 550,
            CategoryId = categoryId
        };

        // Чужий користувач -> 403 Forbidden
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", otherUser.Token);
        var otherResponse = await client.PutAsJsonAsync($"/api/listings/{listingId}", dto);
        Assert.Equal(HttpStatusCode.Forbidden, otherResponse.StatusCode);

        // Власник -> 204 NoContent
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", owner.Token);
        var ownerResponse = await client.PutAsJsonAsync($"/api/listings/{listingId}", dto);
        Assert.Equal(HttpStatusCode.NoContent, ownerResponse.StatusCode);
    }

    [Fact]
    public async Task Search_TreatsSqlInjectionPayloadAsPlainText()
    {
        using var client = _factory.CreateClient();

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MarketplaceDbContext>();
            var category = new Category { Name = $"SqlCat-{Guid.NewGuid():N}" };
            db.Categories.Add(category);
            await db.SaveChangesAsync();

            db.Listings.Add(new Listing
            {
                Title = "Laptop Dell",
                CategoryId = category.Id,
                SellerId = (await RegisterAsync(client, "SqlSeller")).Id,
                Price = 1000
            });
            await db.SaveChangesAsync();
        }

        const string payload = "' OR '1'='1";
        var response = await client.GetAsync($"/api/listings?search={Uri.EscapeDataString(payload)}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var result = await response.Content.ReadFromJsonAsync<PagedResultDto<ListingDto>>();
        Assert.NotNull(result);
        Assert.Empty(result!.Items);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MarketplaceDbContext>();
            var linqRows = await db.Listings
                .AsNoTracking()
                .Where(l => l.Title == payload)
                .ToListAsync();
            Assert.Empty(linqRows);
        }
    }

    [Fact]
    public async Task Listing_ReturnsJsonWithSecurityHeaders_AndPreservesRawTextForXssSafety()
    {
        using var client = _factory.CreateClient();
        var seller = await RegisterAsync(client, "XssSeller");
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", seller.Token);

        int categoryId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MarketplaceDbContext>();
            var category = new Category { Name = $"XssCat-{Guid.NewGuid():N}" };
            db.Categories.Add(category);
            await db.SaveChangesAsync();
            categoryId = category.Id;
        }

        const string xssDescription = "<script>alert('XSS')</script> C# & .NET";
        var createResponse = await client.PostAsJsonAsync("/api/listings", new CreateListingDto
        {
            Title = "Security test item",
            Description = xssDescription,
            Price = 100,
            CategoryId = categoryId
        });
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);

        var created = await createResponse.Content.ReadFromJsonAsync<ListingDto>();
        Assert.NotNull(created);

        var getResponse = await client.GetAsync($"/api/listings/{created!.Id}");
        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        Assert.Equal("application/json", getResponse.Content.Headers.ContentType?.MediaType);
        Assert.Equal("nosniff", getResponse.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", getResponse.Headers.GetValues("X-Frame-Options").Single());

        var loaded = await getResponse.Content.ReadFromJsonAsync<ListingDto>();
        Assert.NotNull(loaded);
        Assert.Equal(xssDescription, loaded!.Description);
    }

    [Fact]
    public async Task Cors_AllowsConfiguredOrigin_AndBlocksUnknownOrigin()
    {
        using var client = _factory.CreateClient();

        using var allowedRequest = new HttpRequestMessage(HttpMethod.Get, "/health");
        allowedRequest.Headers.Add("Origin", "http://localhost:5173");
        var allowedResponse = await client.SendAsync(allowedRequest);
        Assert.Equal(HttpStatusCode.OK, allowedResponse.StatusCode);
        Assert.Equal(
            "http://localhost:5173",
            allowedResponse.Headers.GetValues("Access-Control-Allow-Origin").Single());

        using var blockedRequest = new HttpRequestMessage(HttpMethod.Get, "/health");
        blockedRequest.Headers.Add("Origin", "https://evil.example");
        var blockedResponse = await client.SendAsync(blockedRequest);
        Assert.Equal(HttpStatusCode.OK, blockedResponse.StatusCode);
        Assert.False(blockedResponse.Headers.Contains("Access-Control-Allow-Origin"));
    }

    private async Task<string> CreateAdminAndLoginAsync(HttpClient client)
    {
        var email = $"admin-{Guid.NewGuid():N}@example.com";
        const string password = "AdminPassword123!";

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MarketplaceDbContext>();
            var hasher = new PasswordHasher<User>();
            var admin = new User
            {
                Name = "Test Admin",
                Email = email,
                Role = "Admin"
            };
            admin.PasswordHash = hasher.HashPassword(admin, password);
            db.Users.Add(admin);
            await db.SaveChangesAsync();
        }

        var loginResponse = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest
        {
            Email = email,
            Password = password
        });
        loginResponse.EnsureSuccessStatusCode();
        var auth = await loginResponse.Content.ReadFromJsonAsync<AuthResponse>();
        return auth!.Token;
    }

    private static async Task<AuthResponse> RegisterAsync(HttpClient client, string name)
    {
        var response = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest
        {
            Name = $"{name}-{Guid.NewGuid():N}",
            Email = $"{Guid.NewGuid():N}@example.com",
            Password = "Password123!"
        });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }
}