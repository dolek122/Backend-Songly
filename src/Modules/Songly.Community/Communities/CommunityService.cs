using Microsoft.EntityFrameworkCore;
using Npgsql;
using Songly.Common.Events;
using Songly.Common.Paging;
using Songly.Common.Persistence;
using Songly.Community.Contracts;
using Songly.Community.Domain;
using Songly.Community.Http;
using Songly.Community.Persistence;
using Songly.Profile.Contracts;

namespace Songly.Community.Communities;

/// <summary>Communities, membership and roles.</summary>
/// <remarks>
/// A new membership is published as <see cref="CommunityMemberJoined"/>, an actual change of role as
/// <see cref="CommunityMemberRoleChanged"/>, each after the save.
/// </remarks>
internal sealed class CommunityService(CommunityDbContext db, IProfileDirectory profiles, IDomainEvents events, ModuleTransaction transaction, TimeProvider time)
    : ICommunityMembership, ICommunityDirectory
{
    /// <summary>The creator becomes the owner — and a member, so that lists and counts include them.</summary>
    public async Task<CommunityResponse> CreateAsync(Guid ownerId, CreateCommunityRequest request, CancellationToken cancellationToken)
    {
        await RequireNameFreeAsync(request.Name!, cancellationToken);
        var now = time.GetUtcNow();
        var community = new CommunityEntity(request.Name!, request.Description, ownerId, now);
        db.Communities.Add(community);

        // Saved first: the membership row references the community, and EF Core does not know that
        // (no navigation is mapped), so it would not order the inserts.
        await SaveRespectingUniqueNameAsync(cancellationToken);
        db.Members.Add(new CommunityMember(community.Id, ownerId, CommunityRole.Owner, now));
        await db.SaveChangesAsync(cancellationToken);
        return await ToResponseAsync(community, ownerId, cancellationToken);
    }

    public async Task<CommunityResponse> UpdateAsync(Guid communityId, Guid requesterId, UpdateCommunityRequest request, CancellationToken cancellationToken)
    {
        var community = await RequireOwnedAsync(communityId, requesterId, cancellationToken);

        // Keeping one's own name — in another letter case, too — is not a collision.
        if (!string.Equals(community.Name, request.Name, StringComparison.OrdinalIgnoreCase))
        {
            await RequireNameFreeAsync(request.Name!, cancellationToken);
        }

        community.Update(request.Name!, request.Description);
        await SaveRespectingUniqueNameAsync(cancellationToken);
        return await ToResponseAsync(community, requesterId, cancellationToken);
    }

    /// <summary>
    /// Checking the name before the save is not enough for two requests at once: neither sees the other's row
    /// yet. The index on <c>lower(name)</c> decides (V34, original ADR 0052), and this turns its violation into
    /// the error the second person clicking after the first would get, rather than a generic 409.
    /// </summary>
    private async Task SaveRespectingUniqueNameAsync(CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { ConstraintName: "uq_communities_name_lower" })
        {
            throw new CommunityNameTakenException();
        }
    }

    /// <summary>The memberships go with it (<c>ON DELETE CASCADE</c> inside this module's own tables).</summary>
    public async Task DeleteAsync(Guid communityId, Guid requesterId, CancellationToken cancellationToken)
    {
        await RequireOwnedAsync(communityId, requesterId, cancellationToken);
        await transaction.RunAsync(token => DeleteWithDependentsAsync([communityId], token), cancellationToken);
    }

    /// <summary>
    /// Deletes communities together with what other modules keep in them: <see cref="CommunityDeleted"/>
    /// for each, then the rows. Runs inside a transaction — the caller's (account deletion) or the
    /// one <see cref="DeleteAsync"/> opens — so the posts and the community go together or not at all.
    /// </summary>
    /// <remarks>
    /// The event goes first: <c>posts.community_id</c> references the community, so the posts must
    /// be gone before its row is. Memberships and bans go by <c>ON DELETE CASCADE</c>, which is
    /// within this module.
    /// </remarks>
    public async Task DeleteWithDependentsAsync(IReadOnlyCollection<Guid> communityIds, CancellationToken cancellationToken)
    {
        foreach (var communityId in communityIds)
        {
            await events.PublishAsync(new CommunityDeleted(communityId), cancellationToken);
        }

        await db.Communities.Where(c => communityIds.Contains(c.Id)).ExecuteDeleteAsync(cancellationToken);
    }

    public async Task<CommunityResponse> GetAsync(Guid communityId, Guid viewerId, CancellationToken cancellationToken) =>
        await ToResponseAsync(await RequireAsync(communityId, cancellationToken), viewerId, cancellationToken);

    public async Task<PagedResponse<CommunityResponse>> ListAsync(Guid viewerId, PageQuery page, CancellationToken cancellationToken)
    {
        var communities = await db.Communities.AsNoTracking()
            .OrderBy(c => c.Name).ThenBy(c => c.Id)
            .ToPageAsync(page, community => community, cancellationToken);
        var ids = communities.Content.Select(c => c.Id).ToList();
        var myRoles = await db.Members
            .Where(m => m.UserId == viewerId && ids.Contains(m.CommunityId))
            .ToDictionaryAsync(m => m.CommunityId, m => m.Role, cancellationToken);
        return await ToPageAsync(communities, community => myRoles.TryGetValue(community.Id, out var role) ? role : null, cancellationToken);
    }

    public async Task<PagedResponse<CommunityResponse>> ListMineAsync(Guid userId, PageQuery page, CancellationToken cancellationToken)
    {
        var memberships = await db.Members.AsNoTracking()
            .Where(m => m.UserId == userId)
            .OrderByDescending(m => m.JoinedAt).ThenBy(m => m.CommunityId)
            .ToPageAsync(page, membership => membership, cancellationToken);
        var ids = memberships.Content.Select(m => m.CommunityId).ToList();
        var communities = await db.Communities.AsNoTracking().Where(c => ids.Contains(c.Id)).ToDictionaryAsync(c => c.Id, cancellationToken);
        var roles = memberships.Content.ToDictionary(m => m.CommunityId, m => m.Role);

        var ordered = new PagedResponse<CommunityEntity>(ids.Select(id => communities[id]).ToList(), memberships.Page);
        return await ToPageAsync(ordered, community => roles[community.Id], cancellationToken);
    }

    /// <summary>Idempotent: joining again leaves the membership as it is.</summary>
    public async Task JoinAsync(Guid communityId, Guid userId, CancellationToken cancellationToken)
    {
        var community = await RequireAsync(communityId, cancellationToken);

        // Without this a ban would only be a removal from the list: joining is open and immediate, so
        // the banned user would come back in one request, and moderation would be a race of clicks.
        if (await IsBannedAsync(communityId, userId, cancellationToken))
        {
            throw new BannedFromCommunityException();
        }

        if (!await IsMemberAsync(communityId, userId, cancellationToken))
        {
            var now = time.GetUtcNow();
            db.Members.Add(new CommunityMember(communityId, userId, CommunityRole.Member, now));
            await db.SaveChangesAsync(cancellationToken);
            await events.PublishAsync(new CommunityMemberJoined(communityId, community.OwnerId, userId, now), cancellationToken);
        }
    }

    /// <summary>
    /// Idempotent for someone who is not a member. The owner cannot leave: a community without an
    /// owner would have nobody to hand out roles or delete it.
    /// </summary>
    public async Task LeaveAsync(Guid communityId, Guid userId, CancellationToken cancellationToken)
    {
        await RequireAsync(communityId, cancellationToken);
        var membership = await db.Members.SingleOrDefaultAsync(m => m.CommunityId == communityId && m.UserId == userId, cancellationToken);
        if (membership is null)
        {
            return;
        }

        if (membership.Role == CommunityRole.Owner)
        {
            throw new OwnerCannotLeaveException();
        }

        db.Members.Remove(membership);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<PagedResponse<CommunityMemberResponse>> ListMembersAsync(Guid communityId, PageQuery page, CancellationToken cancellationToken)
    {
        await RequireAsync(communityId, cancellationToken);
        var members = await db.Members.AsNoTracking()
            .Where(m => m.CommunityId == communityId)
            .OrderBy(m => m.JoinedAt).ThenBy(m => m.UserId)
            .ToPageAsync(page, member => member, cancellationToken);
        var ids = members.Content.Select(m => m.UserId).ToList();
        var names = await profiles.DisplayNamesAsync(ids, cancellationToken);
        var avatars = await profiles.AvatarUrlsAsync(ids, cancellationToken);
        return new PagedResponse<CommunityMemberResponse>(
            members.Content.Select(m => new CommunityMemberResponse(m.UserId, names.GetValueOrDefault(m.UserId), avatars.GetValueOrDefault(m.UserId), ToDto(m.Role), m.JoinedAt)).ToList(),
            members.Page);
    }

    /// <summary>
    /// Gives a member a role. <b>The owner only</b> — a moderator able to hand out roles could demote
    /// the owner and take the community over. <c>OWNER</c> cannot be given here, and the owner cannot
    /// be demoted, not even by their own hand: that would leave the community without an owner.
    /// Idempotent: the same role again changes nothing.
    /// </summary>
    public async Task SetMemberRoleAsync(Guid communityId, Guid requesterId, Guid targetUserId, CommunityRoleDto role, CancellationToken cancellationToken)
    {
        await RequireOwnedAsync(communityId, requesterId, cancellationToken);
        if (role == CommunityRoleDto.Owner)
        {
            throw new CannotAssignOwnerRoleException();
        }

        var membership = await db.Members.SingleOrDefaultAsync(m => m.CommunityId == communityId && m.UserId == targetUserId, cancellationToken)
            ?? throw new NotCommunityMemberToModerateException();
        if (membership.Role == CommunityRole.Owner)
        {
            throw new CannotModerateOwnerException();
        }

        var newRole = role == CommunityRoleDto.Moderator ? CommunityRole.Moderator : CommunityRole.Member;
        if (membership.Role == newRole)
        {
            return;
        }

        membership.ChangeRole(newRole);
        await db.SaveChangesAsync(cancellationToken);
        await events.PublishAsync(
            new CommunityMemberRoleChanged(communityId, targetUserId, requesterId, newRole == CommunityRole.Moderator, time.GetUtcNow()),
            cancellationToken);
    }

    /// <summary>
    /// The caller's own standing — including the details of their <b>own</b> ban (original ADR 0015),
    /// the only place the banned user sees its reason and term. The e-mail deliberately does not carry
    /// the reason: mail goes past blocks and is pushed, so a reason in the e-mail would turn a cycle of
    /// ban and unban into delivering any text a moderator writes into someone's inbox. Here one has to
    /// come for it.
    /// </summary>
    /// <remarks>
    /// The membership is checked before the ban: after an expired ban and a return, both rows exist
    /// (the expired ban stays), and the status describes the membership. An expired ban reads as
    /// <c>NONE</c>.
    /// </remarks>
    public async Task<MembershipStatusResponse> MembershipStatusAsync(Guid communityId, Guid userId, CancellationToken cancellationToken)
    {
        await RequireAsync(communityId, cancellationToken);
        var membership = await db.Members.AsNoTracking().SingleOrDefaultAsync(m => m.CommunityId == communityId && m.UserId == userId, cancellationToken);
        if (membership is not null)
        {
            return new MembershipStatusResponse(CommunityMembershipStatus.Member, ToDto(membership.Role), membership.JoinedAt, null);
        }

        var ban = await db.Bans.AsNoTracking().SingleOrDefaultAsync(b => b.CommunityId == communityId && b.UserId == userId, cancellationToken);
        return ban is not null && ban.IsActiveAt(time.GetUtcNow())
            ? new MembershipStatusResponse(
                CommunityMembershipStatus.Banned,
                null,
                null,
                new BanDetailsResponse(ban.Reason, ban.CreatedAt, ban.ExpiresAt, BanMapping.ToDto(ban.AppealStatus), ban.AppealedAt))
            : new MembershipStatusResponse(CommunityMembershipStatus.None, null, null, null);
    }

    /// <summary>An active ban — an expired one counts nowhere (original ADR 0014).</summary>
    public Task<bool> IsBannedAsync(Guid communityId, Guid userId, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        return db.Bans.AnyAsync(b => b.CommunityId == communityId && b.UserId == userId && (b.ExpiresAt == null || b.ExpiresAt > now), cancellationToken);
    }

    public Task<bool> ExistsAsync(Guid communityId, CancellationToken cancellationToken) =>
        db.Communities.AnyAsync(c => c.Id == communityId, cancellationToken);

    public Task<bool> IsMemberAsync(Guid communityId, Guid userId, CancellationToken cancellationToken) =>
        db.Members.AnyAsync(m => m.CommunityId == communityId && m.UserId == userId, cancellationToken);

    public Task<bool> IsOwnerAsync(Guid communityId, Guid userId, CancellationToken cancellationToken) =>
        db.Communities.AnyAsync(c => c.Id == communityId && c.OwnerId == userId, cancellationToken);

    public Task<bool> CanModerateAsync(Guid communityId, Guid userId, CancellationToken cancellationToken) =>
        db.Members.AnyAsync(m => m.CommunityId == communityId && m.UserId == userId && CommunityRoles.Moderating.Contains(m.Role), cancellationToken);

    public async Task<IReadOnlySet<Guid>> ModeratorIdsAsync(Guid communityId, CancellationToken cancellationToken) =>
        (await db.Members
            .Where(m => m.CommunityId == communityId && CommunityRoles.Moderating.Contains(m.Role))
            .Select(m => m.UserId)
            .ToListAsync(cancellationToken))
        .ToHashSet();

    public Task<string?> NameOfAsync(Guid communityId, CancellationToken cancellationToken) =>
        db.Communities.Where(c => c.Id == communityId).Select(c => (string?)c.Name).SingleOrDefaultAsync(cancellationToken);

    private async Task RequireNameFreeAsync(string name, CancellationToken cancellationToken)
    {
        var lower = name.ToLowerInvariant();
        if (await db.Communities.AnyAsync(c => c.Name.ToLower() == lower, cancellationToken))
        {
            throw new CommunityNameTakenException();
        }
    }

    public async Task<CommunityEntity> RequireAsync(Guid communityId, CancellationToken cancellationToken) =>
        await db.Communities.SingleOrDefaultAsync(c => c.Id == communityId, cancellationToken) ?? throw new CommunityNotFoundException();

    private async Task<CommunityEntity> RequireOwnedAsync(Guid communityId, Guid requesterId, CancellationToken cancellationToken)
    {
        var community = await RequireAsync(communityId, cancellationToken);
        return community.OwnerId == requesterId ? community : throw new NotCommunityOwnerException();
    }

    private async Task<CommunityResponse> ToResponseAsync(CommunityEntity community, Guid viewerId, CancellationToken cancellationToken)
    {
        var role = await db.Members.Where(m => m.CommunityId == community.Id && m.UserId == viewerId).Select(m => (CommunityRole?)m.Role).SingleOrDefaultAsync(cancellationToken);
        var page = new PagedResponse<CommunityEntity>([community], new PageMetadata(1, 0, 1, 1));
        return (await ToPageAsync(page, _ => role, cancellationToken)).Content[0];
    }

    /// <summary>Member counts and owners' names for a whole page in one query each — no N+1 to profile.</summary>
    private async Task<PagedResponse<CommunityResponse>> ToPageAsync(PagedResponse<CommunityEntity> page, Func<CommunityEntity, CommunityRole?> myRole, CancellationToken cancellationToken)
    {
        var ids = page.Content.Select(c => c.Id).ToList();
        var counts = await db.Members
            .Where(m => ids.Contains(m.CommunityId))
            .GroupBy(m => m.CommunityId)
            .Select(group => new { group.Key, Count = group.LongCount() })
            .ToDictionaryAsync(row => row.Key, row => row.Count, cancellationToken);
        var ownerIds = page.Content.Select(c => c.OwnerId).Distinct().ToList();
        var names = await profiles.DisplayNamesAsync(ownerIds, cancellationToken);
        var avatars = await profiles.AvatarUrlsAsync(ownerIds, cancellationToken);

        return new PagedResponse<CommunityResponse>(
            page.Content.Select(c => new CommunityResponse(
                c.Id,
                c.Name,
                c.Description,
                c.OwnerId,
                names.GetValueOrDefault(c.OwnerId),
                avatars.GetValueOrDefault(c.OwnerId),
                counts.GetValueOrDefault(c.Id),
                myRole(c) is { } role ? ToDto(role) : null,
                c.CreatedAt)).ToList(),
            page.Page);
    }

    private static CommunityRoleDto ToDto(CommunityRole role) => role switch
    {
        CommunityRole.Owner => CommunityRoleDto.Owner,
        CommunityRole.Moderator => CommunityRoleDto.Moderator,
        CommunityRole.Member => CommunityRoleDto.Member,
        _ => throw new InvalidOperationException($"Unknown community role {role}"),
    };
}
