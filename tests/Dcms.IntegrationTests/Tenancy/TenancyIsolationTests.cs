using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Dcms.IntegrationTests.Tenancy;

[Collection(AdminApiCollection.Name)]
public class TenancyIsolationTests(AdminApiFixture fixture)
{
    private static readonly Guid SuperAdmin = Guid.NewGuid();

    // The X-Dcms-Tenant header carries the tenant SLUG (Finbuckle resolves by identifier).
    private HttpRequestMessage Req(HttpMethod method, string url, Guid sub, string roles = "", string? tenantSlug = null, object? body = null)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Add("X-Test-Sub", sub.ToString());
        req.Headers.Add("X-Test-Email", $"{sub:N}@dcms.test");
        if (!string.IsNullOrEmpty(roles))
        {
            req.Headers.Add("X-Test-Roles", roles);
        }
        if (tenantSlug is not null)
        {
            req.Headers.Add("X-Dcms-Tenant", tenantSlug);
        }
        if (body is not null)
        {
            req.Content = JsonContent.Create(body);
        }
        return req;
    }

    private async Task<Guid> CreateTenantAsync(HttpClient client, string slug, Guid owner, CancellationToken ct)
    {
        var res = await client.SendAsync(Req(HttpMethod.Post, "/api/admin/tenants", SuperAdmin, "SuperAdmin",
            body: new { slug, name = slug, ownerUserId = owner, ownerEmail = $"{owner:N}@dcms.test" }), ct);
        res.StatusCode.Should().Be(HttpStatusCode.Created);
        var json = await res.Content.ReadFromJsonAsync<JsonElement>(ct);
        return json.GetProperty("tenantId").GetGuid();
    }

    private async Task<Guid> RoleIdAsync(HttpClient client, Guid actor, string tenantSlug, string roleName, CancellationToken ct)
    {
        var res = await client.SendAsync(Req(HttpMethod.Get, "/api/admin/roles", actor, tenantSlug: tenantSlug), ct);
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        var roles = await res.Content.ReadFromJsonAsync<JsonElement>(ct);
        return roles.EnumerateArray().First(r => r.GetProperty("name").GetString() == roleName).GetProperty("id").GetGuid();
    }

    [DockerFact]
    public async Task Owner_reads_own_tenant_roles_but_is_forbidden_in_another_tenant()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = fixture.Factory.CreateClient();
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();
        var slugA = "iso-a-" + Guid.NewGuid().ToString("N")[..8];
        var slugB = "iso-b-" + Guid.NewGuid().ToString("N")[..8];

        await CreateTenantAsync(client, slugA, userA, ct);
        await CreateTenantAsync(client, slugB, userB, ct);

        var ownOk = await client.SendAsync(Req(HttpMethod.Get, "/api/admin/roles", userA, tenantSlug: slugA), ct);
        ownOk.StatusCode.Should().Be(HttpStatusCode.OK);

        var crossDenied = await client.SendAsync(Req(HttpMethod.Get, "/api/admin/roles", userA, tenantSlug: slugB), ct);
        crossDenied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [DockerFact]
    public async Task Me_tenants_lists_only_tenants_the_user_belongs_to()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = fixture.Factory.CreateClient();
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();

        var tenantA = await CreateTenantAsync(client, "mine-a-" + Guid.NewGuid().ToString("N")[..8], userA, ct);
        await CreateTenantAsync(client, "mine-b-" + Guid.NewGuid().ToString("N")[..8], userB, ct);

        var res = await client.SendAsync(Req(HttpMethod.Get, "/api/admin/me/tenants", userA), ct);
        var tenants = await res.Content.ReadFromJsonAsync<JsonElement>(ct);
        var ids = tenants.EnumerateArray().Select(t => t.GetProperty("tenantId").GetGuid()).ToList();
        ids.Should().Contain(tenantA);
        ids.Should().HaveCount(1);
    }

    [DockerFact]
    public async Task Invitation_accept_grants_access_and_role_assignment_invalidates_permission_cache()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = fixture.Factory.CreateClient();
        var owner = Guid.NewGuid();
        var invitee = Guid.NewGuid();
        var slug = "inv-" + Guid.NewGuid().ToString("N")[..8];

        await CreateTenantAsync(client, slug, owner, ct);
        var memberRoleId = await RoleIdAsync(client, owner, slug, "Member", ct);
        var ownerRoleId = await RoleIdAsync(client, owner, slug, "Owner", ct);

        // Owner invites the invitee with the (low-privilege) Member role.
        var inviteRes = await client.SendAsync(Req(HttpMethod.Post, "/api/admin/invitations", owner, tenantSlug: slug,
            body: new { email = $"{invitee:N}@dcms.test", roleIds = new[] { memberRoleId.ToString() } }), ct);
        inviteRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var token = (await inviteRes.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("token").GetString();

        // Invitee accepts → becomes a Member.
        var acceptRes = await client.SendAsync(Req(HttpMethod.Post, "/api/admin/invitations/accept", invitee,
            body: new { token }), ct);
        acceptRes.StatusCode.Should().Be(HttpStatusCode.OK);

        // Member lacks RolesManage → forbidden. This also warms the perm cache.
        var beforeUpgrade = await client.SendAsync(Req(HttpMethod.Get, "/api/admin/roles", invitee, tenantSlug: slug), ct);
        beforeUpgrade.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await beforeUpgrade.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("detail").GetString()
            .Should().Contain("roles:manage", "they can ask their owner for it");

        // Find the invitee's membership and grant the Owner role.
        var membersRes = await client.SendAsync(Req(HttpMethod.Get, "/api/admin/members", owner, tenantSlug: slug), ct);
        var members = await membersRes.Content.ReadFromJsonAsync<JsonElement>(ct);
        var membershipId = members.EnumerateArray()
            .First(m => m.GetProperty("userId").GetGuid() == invitee)
            .GetProperty("membershipId").GetGuid();

        var assignRes = await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/members/{membershipId}/roles",
            owner, tenantSlug: slug, body: new { roleId = ownerRoleId.ToString() }), ct);
        assignRes.StatusCode.Should().Be(HttpStatusCode.NoContent);

        // Cache was invalidated on assignment → now allowed.
        var afterUpgrade = await client.SendAsync(Req(HttpMethod.Get, "/api/admin/roles", invitee, tenantSlug: slug), ct);
        afterUpgrade.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [DockerFact]
    public async Task Roles_manager_cannot_mint_a_role_beyond_their_own_permissions()
    {
        // SEC-06: a delegated roles:manage holder is bounded by their own effective permissions.
        // Without the grant guard they could author a role carrying members:manage (or Owner's
        // everything), assign it to themselves, and escalate out of the box they were put in.
        var ct = TestContext.Current.CancellationToken;
        var client = fixture.Factory.CreateClient();
        var owner = Guid.NewGuid();
        var manager = Guid.NewGuid();
        var slug = "esc-" + Guid.NewGuid().ToString("N")[..8];

        await CreateTenantAsync(client, slug, owner, ct);

        // The owner builds a limited role: enough to manage roles and read media, and nothing
        // else. This is the caller's whole effective set once they hold only this role.
        var createLimited = await client.SendAsync(Req(HttpMethod.Post, "/api/admin/roles", owner, tenantSlug: slug,
            body: new { name = "PermManager", permissions = new[] { "roles:manage", "media:read" } }), ct);
        createLimited.StatusCode.Should().Be(HttpStatusCode.Created);
        var limitedRoleId = (await createLimited.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetGuid();

        // Bring the manager in on exactly that role (invite → accept → assign, as a real one would).
        var invite = await client.SendAsync(Req(HttpMethod.Post, "/api/admin/invitations", owner, tenantSlug: slug,
            body: new { email = $"{manager:N}@dcms.test", roleIds = new[] { limitedRoleId.ToString() } }), ct);
        invite.StatusCode.Should().Be(HttpStatusCode.Created);
        var token = (await invite.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("token").GetString();
        var accept = await client.SendAsync(Req(HttpMethod.Post, "/api/admin/invitations/accept", manager,
            body: new { token }), ct);
        accept.StatusCode.Should().Be(HttpStatusCode.OK);

        // A role that is a subset of what the manager holds is allowed.
        var withinRights = await client.SendAsync(Req(HttpMethod.Post, "/api/admin/roles", manager, tenantSlug: slug,
            body: new { name = "MediaViewer", permissions = new[] { "media:read" } }), ct);
        withinRights.StatusCode.Should().Be(HttpStatusCode.Created);

        // A role carrying a permission the manager does NOT hold is refused — the escalation.
        var beyondRights = await client.SendAsync(Req(HttpMethod.Post, "/api/admin/roles", manager, tenantSlug: slug,
            body: new { name = "ShadowAdmin", permissions = new[] { "members:manage" } }), ct);
        beyondRights.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // And they cannot widen the role they hold to grant themselves more, either.
        var widenSelf = await client.SendAsync(Req(HttpMethod.Put, $"/api/admin/roles/{limitedRoleId}", manager,
            tenantSlug: slug,
            body: new { name = "PermManager", permissions = new[] { "roles:manage", "media:read", "members:manage" } }), ct);
        widenSelf.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [DockerFact]
    public async Task Deleting_a_role_takes_its_access_away_at_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = fixture.Factory.CreateClient();
        var owner = Guid.NewGuid();
        var member = Guid.NewGuid();
        var slug = "gone-" + Guid.NewGuid().ToString("N")[..8];
        await CreateTenantAsync(client, slug, owner, ct);
        var created = await client.SendAsync(Req(HttpMethod.Post, "/api/admin/roles", owner, tenantSlug: slug,
            body: new { name = "Reader", permissions = new[] { "content:read" } }), ct);
        var roleId = (await created.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetGuid();
        var invite = await client.SendAsync(Req(HttpMethod.Post, "/api/admin/invitations", owner, tenantSlug: slug,
            body: new { email = $"{member:N}@dcms.test", roleIds = new[] { roleId.ToString() } }), ct);
        var token = (await invite.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("token").GetString();
        (await client.SendAsync(Req(HttpMethod.Post, "/api/admin/invitations/accept", member, body: new { token }), ct)).EnsureSuccessStatusCode();
        Task<HttpResponseMessage> Read() =>
            client.SendAsync(Req(HttpMethod.Get, $"/api/admin/content?instanceId={Guid.NewGuid()}", member, tenantSlug: slug), ct);
        (await Read()).StatusCode.Should().Be(HttpStatusCode.OK);

        (await client.SendAsync(Req(HttpMethod.Delete, $"/api/admin/roles/{roleId}", owner, tenantSlug: slug), ct))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await Read()).StatusCode.Should().Be(HttpStatusCode.Forbidden, "not once a cached permission expires");
    }
}
