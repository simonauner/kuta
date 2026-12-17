using System.Net;
using System.Net.Http.Json;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

public class SocialTests(KutaFactory factory) : IClassFixture<KutaFactory>
{
    [Fact]
    public async Task Read_rule_checks_visibility_direction_and_approval_in_postgres()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var conn = await factory.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var owner = Guid.NewGuid();
        var viewer = Guid.NewGuid();
        var id = Guid.NewGuid();
        await conn.ExecuteAsync("""
            insert into auth.users (id) values (@owner), (@viewer);
            insert into users (id, display_name) values (@owner, 'Owner'), (@viewer, 'Viewer');
            insert into activities (id, user_id, source, started_at, duration_s, distance_m)
            values (@id, @owner, 'manual', now(), 1800, 5000)
            """, new { owner, viewer, id }, tx);
        async Task<bool> Read(Guid userId) => await conn.ExecuteScalarAsync<bool>(
            $"select exists(select 1 from activities a where a.id = @id and {SocialEndpoints.CanRead})", new { id, userId }, tx);
        foreach (var relation in new[] { "none", "pending", "accepted", "reverse" })
        {
            await conn.ExecuteAsync("delete from follows where follower_id in (@owner, @viewer)", new { owner, viewer }, tx);
            if (relation != "none")
                await conn.ExecuteAsync("""
                    insert into follows (follower_id, following_id, accepted_at)
                    values (@follower, @following, @accepted)
                    """, new { follower = relation == "reverse" ? owner : viewer,
                    following = relation == "reverse" ? viewer : owner,
                    accepted = relation == "pending" ? (DateTime?)null : DateTime.UtcNow }, tx);
            foreach (var privacy in new[] { "private", "followers", "public" })
            {
                await conn.ExecuteAsync("update activities set privacy = @privacy where id = @id", new { privacy, id }, tx);
                Assert.True(await Read(owner));
                Assert.Equal(privacy == "public" || privacy == "followers" && relation == "accepted", await Read(viewer));
                var profile = await SocialEndpoints.ReadFeedAsync(conn, viewer, runnerId: owner);
                Assert.Equal(privacy == "public" || privacy == "followers" && relation == "accepted" ? 1 : 0, profile.Items.Count);
                Assert.All(profile.Items, item => Assert.Equal(owner, item.UserId));
                Assert.Single((await SocialEndpoints.ReadFeedAsync(conn, owner, runnerId: owner)).Items);
            }
        }
        Assert.True(await conn.ExecuteScalarAsync<bool>("select relrowsecurity from pg_class where oid = 'follows'::regclass", transaction: tx));
        foreach (var role in new[] { "anon", "authenticated" })
            Assert.False(await conn.ExecuteScalarAsync<bool>("select has_table_privilege(@role, 'follows', 'SELECT,INSERT,UPDATE,DELETE')", new { role }, tx));
        await tx.RollbackAsync(ct);
    }

    [Fact]
    public async Task Feed_can_hide_commutes()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var conn = await factory.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var owner = Guid.NewGuid();
        await conn.ExecuteAsync("""
            insert into auth.users (id) values (@owner);
            insert into users (id, display_name) values (@owner, 'Owner');
            insert into activities (user_id, source, started_at, duration_s, distance_m, tags)
            values (@owner, 'manual', now(), 1800, 5000, '{commute,easy}'), (@owner, 'manual', now(), 1800, 5000, '{easy}')
            """, new { owner }, tx);
        Assert.Equal(2, (await SocialEndpoints.ReadFeedAsync(conn, owner)).Items.Count);
        Assert.Single((await SocialEndpoints.ReadFeedAsync(conn, owner, hideCommutes: true)).Items);
        await tx.RollbackAsync(ct);
    }

    [Fact]
    public async Task Garmin_attribution_shows_the_watch_to_everyone_and_Garmin_activities_stay_hidden_from_followers()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var conn = await factory.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var owner = Guid.NewGuid();
        var viewer = Guid.NewGuid();
        var id = Guid.NewGuid();
        await conn.ExecuteAsync("""
            insert into auth.users (id) values (@owner), (@viewer);
            insert into users (id, display_name) values (@owner, 'Owner'), (@viewer, 'Viewer');
            insert into follows (follower_id, following_id, accepted_at) values (@viewer, @owner, now());
            insert into activities (id, user_id, source, device, started_at, duration_s, distance_m, privacy)
            values (@id, @owner, 'garmin', 'Forerunner 965', now(), 1800, 5000, 'private')
            """, new { owner, viewer, id }, tx);
        Assert.Equal("Garmin Forerunner 965", Assert.Single((await SocialEndpoints.ReadFeedAsync(conn, owner)).Items).Attribution);
        // Garmin's guidelines want the model for every viewer, not only the owner.
        Assert.Equal("Garmin Forerunner 965", await conn.ExecuteScalarAsync<string>(
            $"select {GarminAttribution.Sql("a")} from activities a where a.id = @id", new { id, userId = viewer }, tx));
        Assert.Empty((await SocialEndpoints.ReadFeedAsync(conn, viewer)).Items);
        // Garmin activities follow the owner's privacy like any other activity.
        await conn.ExecuteAsync("update activities set privacy = 'followers' where id = @id", new { id }, tx);
        Assert.Equal("Garmin Forerunner 965", Assert.Single((await SocialEndpoints.ReadFeedAsync(conn, viewer)).Items).Attribution);
        // Without a product name, manufacturer + code is stored, which already starts with Garmin.
        await conn.ExecuteAsync("update activities set device = 'Garmin 4315' where id = @id", new { id }, tx);
        Assert.Equal("Garmin 4315", (await ActivityEndpoints.ReadDetailAsync(conn, owner, id, ct, tx))!.Attribution);
        await conn.ExecuteAsync("update activities set device = 'unknown' where id = @id", new { id }, tx);
        Assert.Equal("Garmin", (await ActivityEndpoints.ReadDetailAsync(conn, owner, id, ct, tx))!.Attribution);
        await conn.ExecuteAsync("update activities set source = 'fit' where id = @id", new { id }, tx);
        Assert.Null((await ActivityEndpoints.ReadDetailAsync(conn, owner, id, ct, tx))!.Attribution);
        await tx.RollbackAsync(ct);
    }

    [Fact]
    public async Task Feed_shows_the_most_notable_record_only_to_the_owner()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var conn = await factory.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var owner = Guid.NewGuid();
        var viewer = Guid.NewGuid();
        Guid older = Guid.NewGuid(), newer = Guid.NewGuid(), slower = Guid.NewGuid(), slowest = Guid.NewGuid(),
            excluded = Guid.NewGuid();
        await conn.ExecuteAsync("""
            insert into auth.users (id) values (@owner), (@viewer);
            insert into users (id, display_name) values (@owner, 'Owner'), (@viewer, 'Viewer');
            insert into activities (id, user_id, source, started_at, duration_s, moving_s, distance_m, privacy, exclude_from_records)
            values (@older, @owner, 'manual', '2025-06-01T08:00Z', 1800, 1700, 6000, 'public', false),
                (@newer, @owner, 'manual', '2026-06-01T08:00Z', 1800, null, 6000, 'public', false),
                (@slower, @owner, 'manual', '2026-07-01T08:00Z', 1800, null, 6000, 'public', false),
                (@slowest, @owner, 'manual', '2027-07-01T08:00Z', 1800, null, 6000, 'public', false),
                (@excluded, @owner, 'manual', '2026-08-01T08:00Z', 1800, null, 6000, 'public', true);
            insert into best_efforts (activity_id, user_id, distance_m, elapsed_s, start_offset_s, achieved_at)
            select e.id, @owner, e.distance_m, e.elapsed_s, 0, a.started_at
            from (values (@older, 5000, 1500), (@older, 1000, 280), (@newer, 5000, 1400), (@newer, 1000, 290),
                (@slower, 1000, 300), (@slowest, 1000, 310), (@excluded, 5000, 1000)) e(id, distance_m, elapsed_s)
            join activities a using (id)
            """, new { owner, viewer, older, newer, slower, slowest, excluded }, tx);
        var own = (await SocialEndpoints.ReadFeedAsync(conn, owner)).Items.ToDictionary(i => i.Id);
        // A higher place wins; among equals, the longest distance.
        Assert.Equal(("current", 5000, 2), (own[newer].RecordStatus, own[newer].RecordDistanceM, own[newer].RecordCount));
        Assert.Equal(("current", 1000, 2), (own[older].RecordStatus, own[older].RecordDistanceM, own[older].RecordCount));
        Assert.Equal(("third", 1000), (own[slower].RecordStatus, own[slower].RecordDistanceM));
        // Below the top three, the year best of the UTC year of the effort.
        Assert.Equal(("year", 2027, 1), (own[slowest].RecordStatus, own[slowest].RecordYear, own[slowest].RecordCount));
        Assert.Equal((null, 0), (own[excluded].RecordStatus, own[excluded].RecordCount));
        Assert.Equal(1700, own[older].MovingS);
        Assert.All((await SocialEndpoints.ReadFeedAsync(conn, viewer, runnerId: owner)).Items,
            item => Assert.Equal((null, 0), (item.RecordStatus, item.RecordCount)));
        await tx.RollbackAsync(ct);
    }

    // A start at a known place (a race) must not reveal the offset used for the owner's other starts.
    [Fact]
    public async Task Map_preview_zones_use_separate_offsets_for_separate_places()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var conn = await factory.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var owner = Guid.NewGuid();
        var viewer = Guid.NewGuid();
        await conn.ExecuteAsync("""
            insert into auth.users (id) values (@owner), (@viewer);
            insert into users (id, display_name, privacy_seed)
            values (@owner, 'Owner', '00000000-0000-0000-0000-000000000003'), (@viewer, 'Viewer', gen_random_uuid());
            insert into activities (user_id, source, started_at, duration_s, distance_m, privacy, route)
            select @owner, 'manual', now() - make_interval(hours => n), 1800, 5000, 'public',
                st_geogfromtext(format('LINESTRING(0 %s,0.05 %s)', lat, lat))
            from (values (1, 0.0), (2, 0.0), (3, 0.1)) starts(n, lat)
            """, new { owner, viewer }, tx);
        // Distance from each true start to where its preview begins: equal for the same place, different elsewhere.
        var items = (await SocialEndpoints.ReadFeedAsync(conn, viewer, runnerId: owner)).Items;
        var distances = new List<double>();
        foreach (var (item, latitude) in items.Zip(new[] { 0.0, 0.0, 0.1 }))
            distances.Add(await conn.ExecuteScalarAsync<double>("""
                select round(st_distance(st_geomfromgeojson(@json)::geography, st_setsrid(st_makepoint(0, @latitude), 4326)::geography))
                """, new { json = item.RouteGeoJson, latitude }, tx));
        Assert.Equal(distances[0], distances[1]);
        Assert.NotEqual(distances[0], distances[2]);
        await tx.RollbackAsync(ct);
    }

    [Fact]
    public async Task Map_previews_hide_start_end_zones_and_never_bridge_return_visits()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var conn = await factory.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var owner = Guid.NewGuid();
        var viewer = Guid.NewGuid();
        var id = Guid.NewGuid();
        await conn.ExecuteAsync("""
            insert into auth.users (id) values (@owner), (@viewer);
            insert into users (id, display_name, privacy_seed)
            values (@owner, 'Owner', '00000000-0000-0000-0000-000000000003'), (@viewer, 'Viewer', gen_random_uuid());
            insert into follows (follower_id, following_id, accepted_at) values (@viewer, @owner, now());
            insert into activities (id, user_id, source, started_at, duration_s, distance_m, privacy, route)
            values (@id, @owner, 'manual', now(), 1800, 5000, 'followers',
                st_geogfromtext('LINESTRING(0 0,0.02 0,0.0001 0.001,0.02 0.002,0.04 0.002)'))
            """, new { owner, viewer, id }, tx);
        var own = Assert.Single((await SocialEndpoints.ReadFeedAsync(conn, owner)).Items);
        var shared = Assert.Single((await SocialEndpoints.ReadFeedAsync(conn, viewer)).Items);
        Assert.NotNull(own.RouteGeoJson);
        Assert.NotNull(shared.RouteGeoJson);
        Assert.NotEqual(own.RouteGeoJson, shared.RouteGeoJson);
        using var route = System.Text.Json.JsonDocument.Parse(shared.RouteGeoJson);
        Assert.Equal("MultiLineString", route.RootElement.GetProperty("type").GetString());
        foreach (var endpoint in new[] { "st_startpoint", "st_endpoint" })
        {
            // Check the entire preview geometry, not just vertices: a chord must not expose a hidden zone.
            var distance = await conn.ExecuteScalarAsync<double>($"""
                select st_distance(st_geomfromgeojson(@json)::geography, {endpoint}(route::geometry)::geography)
                from activities where id = @id
                """, new { id, json = shared.RouteGeoJson }, tx);
            Assert.True(distance >= 500, $"Preview entered protected zone: {distance} m");
        }
        // The seed moves the zone: the clip points are no longer 1010 m from the true start, so they cannot be fitted to
        // a circle around it.
        var startDistance = await conn.ExecuteScalarAsync<double>("""
            select st_distance(st_geomfromgeojson(@json)::geography, st_startpoint(route::geometry)::geography)
            from activities where id = @id
            """, new { id, json = shared.RouteGeoJson }, tx);
        Assert.True(Math.Abs(startDistance - 1010) > 20, $"Zone is centred on the start: {startDistance} m");
        await conn.ExecuteAsync("insert into privacy_places (user_id, name, latitude, longitude, radius_m) values (@owner, 'Synthetic private place', 0.002, 0.02, 200)", new { owner }, tx);
        var masked = Assert.Single((await SocialEndpoints.ReadFeedAsync(conn, viewer)).Items);
        var placeDistance = await conn.ExecuteScalarAsync<double>("select st_distance(st_geomfromgeojson(@json)::geography, st_setsrid(st_makepoint(0.02, 0.002), 4326)::geography)", new { json = masked.RouteGeoJson }, tx);
        Assert.True(placeDistance >= 200);
        Assert.Equal(own.RouteGeoJson, Assert.Single((await SocialEndpoints.ReadFeedAsync(conn, owner)).Items).RouteGeoJson);
        await conn.ExecuteAsync("update activities set route = st_geogfromtext('LINESTRING(0 0,0.001 0)') where id = @id", new { id }, tx);
        Assert.Null(Assert.Single((await SocialEndpoints.ReadFeedAsync(conn, viewer)).Items).RouteGeoJson);
        Assert.NotNull(Assert.Single((await SocialEndpoints.ReadFeedAsync(conn, owner)).Items).RouteGeoJson);
        await conn.ExecuteAsync("update activities set route = null where id = @id", new { id }, tx);
        Assert.Null(Assert.Single((await SocialEndpoints.ReadFeedAsync(conn, owner)).Items).RouteGeoJson);
        await tx.RollbackAsync(ct);
    }

    [Fact]
    public async Task Follow_request_approval_feed_shared_detail_and_revocation_work_over_http()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var conn = await factory.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(ct);
        using var owner = factory.CreateClient();
        using var viewer = factory.CreateClient();
        var suffix = Guid.NewGuid().ToString("N");
        var ownerEmail = $"owner-{suffix}@example.com";
        var viewerEmail = $"viewer-{suffix}@example.com";
        try
        {
            await TestSession.CreateRunnerAsync(factory, owner, conn, ownerEmail, $"Owner {suffix}", ct);
            await TestSession.CreateRunnerAsync(factory, viewer, conn, viewerEmail, "Viewer", ct);
            var ownerId = await conn.ExecuteScalarAsync<Guid>("select id from auth.users where email = @ownerEmail", new { ownerEmail });
            var viewerId = await conn.ExecuteScalarAsync<Guid>("select id from auth.users where email = @viewerEmail", new { viewerEmail });
            var activityId = Guid.NewGuid();
            await conn.ExecuteAsync("""
                insert into activities (id, user_id, source, title, started_at, duration_s, distance_m, privacy, avg_hr, max_hr, device,
                                        aerobic_training_effect, anaerobic_training_effect, calories)
                values (@activityId, @ownerId, 'manual', 'Shared test', now(), 1800, 5000, 'followers', 140, 170, 'Private watch', 3.1, 0.5, 304);
                update activities set route = st_geogfromtext('LINESTRING(18 59,18.02 59.01,18.04 59.02)') where id = @activityId;
                insert into activity_streams (activity_id, t, dist, hr, lat, lon)
                values (@activityId, '{0,1800}', '{0,5000}', '{140,150}', '{59,59.1}', '{18,18.1}');
                insert into activity_laps (activity_id, lap_index, start_s, duration_s, distance_m, avg_hr, max_hr)
                values (@activityId, 0, 0, 1800, 5000, 140, 170);
                insert into best_efforts (activity_id, user_id, distance_m, elapsed_s, start_offset_s, achieved_at)
                values (@activityId, @ownerId, 1000, 360, 0, now())
                """, new { activityId, ownerId });
            Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync($"/api/feed?beforeId={activityId}", ct)).StatusCode);
            using var anonymous = factory.CreateClient();
            foreach (var path in new[] { "/api/feed", "/api/follows", $"/api/runners/{ownerId}", $"/api/runners/{ownerId}/activities", $"/api/activities/{activityId}" })
                Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(path, ct)).StatusCode);
            // No directory or search endpoint may disclose runner names, even to signed-in users.
            foreach (var client in new[] { anonymous, viewer })
                foreach (var path in new[] { "/api/runners", $"/api/runners?q={suffix}" })
                    Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(path, ct)).StatusCode);
            var profile = (await viewer.GetFromJsonAsync<Runner>($"/api/runners/{ownerId}", ct))!;
            Assert.Equal(ownerId, profile.Id);
            Assert.Equal($"Owner {suffix}", profile.DisplayName);
            Assert.Equal("none", profile.Status);
            Assert.Empty((await viewer.GetFromJsonAsync<FeedPage>($"/api/runners/{ownerId}/activities", ct))!.Items);
            Assert.Equal(HttpStatusCode.NotFound, (await viewer.GetAsync($"/api/runners/{Guid.NewGuid()}", ct)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await viewer.GetAsync($"/api/runners/{Guid.NewGuid()}/activities", ct)).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync($"/api/runners/{ownerId}/activities?beforeId={activityId}", ct)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await viewer.PostAsync($"/api/following/{viewerId}", null, ct)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await viewer.PostAsync($"/api/following/{Guid.NewGuid()}", null, ct)).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await viewer.PostAsync($"/api/following/{ownerId}", null, ct)).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await viewer.PostAsync($"/api/following/{ownerId}", null, ct)).StatusCode);
            Assert.Equal("pending", Assert.Single((await owner.GetFromJsonAsync<FollowLists>("/api/follows", ct))!.Followers).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await viewer.PutAsync($"/api/followers/{ownerId}", null, ct)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await viewer.GetAsync($"/api/activities/{activityId}", ct)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await viewer.GetAsync($"/api/activities/{activityId}/best-efforts", ct)).StatusCode);
            Assert.Empty((await viewer.GetFromJsonAsync<FeedPage>("/api/feed", ct))!.Items);
            Assert.Equal(HttpStatusCode.NoContent, (await owner.PutAsync($"/api/followers/{viewerId}", null, ct)).StatusCode);
            // Repeated requests cannot reset an approved relationship.
            Assert.Equal(HttpStatusCode.NoContent, (await viewer.PostAsync($"/api/following/{ownerId}", null, ct)).StatusCode);
            Assert.Equal("accepted", Assert.Single((await viewer.GetFromJsonAsync<FollowLists>("/api/follows", ct))!.Following).Status);
            var item = Assert.Single((await viewer.GetFromJsonAsync<FeedPage>("/api/feed", ct))!.Items);
            Assert.Equal(activityId, item.Id);
            Assert.Equal(ownerId, item.UserId);
            Assert.NotNull(item.RouteGeoJson);
            // Heart rate and calories are health data: in the feed only for the owner.
            Assert.Equal((null, null), (item.AvgHr, item.Calories));
            var ownItem = Assert.Single((await owner.GetFromJsonAsync<FeedPage>("/api/feed", ct))!.Items, i => i.Id == activityId);
            Assert.Equal(((short?)140, (int?)304), (ownItem.AvgHr, ownItem.Calories));
            Assert.Equal(activityId, Assert.Single((await viewer.GetFromJsonAsync<FeedPage>($"/api/runners/{ownerId}/activities", ct))!.Items).Id);
            Assert.Equal("accepted", (await viewer.GetFromJsonAsync<Runner>($"/api/runners/{ownerId}", ct))!.Status);
            var detail = (await viewer.GetFromJsonAsync<ActivityDetail>($"/api/activities/{activityId}", ct))!;
            Assert.Null(detail.AvgHr);
            Assert.Null(detail.MaxHr);
            Assert.Null(detail.Device);
            Assert.Equal((null, null), (detail.AerobicTrainingEffect, detail.AnaerobicTrainingEffect));
            Assert.Null(detail.Calories);
            Assert.Null(detail.Streams!.Hr);
            Assert.Null(detail.Streams.Lat);
            Assert.Null(detail.Streams.Lon);
            Assert.Null(Assert.Single(detail.Laps).AvgHr);
            Assert.Null(Assert.Single(detail.Laps).MaxHr);
            Assert.Empty(detail.EquipmentIds);
            var ownDetail = (await owner.GetFromJsonAsync<ActivityDetail>($"/api/activities/{activityId}", ct))!;
            Assert.Equal((short)140, ownDetail.AvgHr);
            Assert.Equal((3.1f, 0.5f), (ownDetail.AerobicTrainingEffect, ownDetail.AnaerobicTrainingEffect));
            Assert.Equal(304, ownDetail.Calories);
            Assert.NotNull(ownDetail.Streams!.Lat);
            Assert.Null(Assert.Single((await viewer.GetFromJsonAsync<ActivityBestEffort[]>($"/api/activities/{activityId}/best-efforts", ct))!).RecordStatus);
            var update = new { title = "Shared test", tags = Array.Empty<string>(), equipmentIds = Array.Empty<Guid>(), privacy = "public" };
            Assert.Equal(HttpStatusCode.NotFound, (await viewer.PutAsJsonAsync($"/api/activities/{activityId}", update, ct)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await viewer.DeleteAsync($"/api/activities/{activityId}", ct)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await viewer.PostAsync($"/api/activities/{activityId}/best-efforts/recalculate", null, ct)).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync($"/api/followers/{viewerId}", ct)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await viewer.GetAsync($"/api/activities/{activityId}", ct)).StatusCode);
            Assert.Empty((await viewer.GetFromJsonAsync<FeedPage>("/api/feed", ct))!.Items);
            Assert.Equal(HttpStatusCode.NoContent, (await owner.PutAsJsonAsync($"/api/activities/{activityId}", update, ct)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync($"/api/activities/{activityId}", ct)).StatusCode);
            Assert.Equal(activityId, Assert.Single((await viewer.GetFromJsonAsync<FeedPage>($"/api/runners/{ownerId}/activities", ct))!.Items).Id);
            Assert.Equal("none", (await viewer.GetFromJsonAsync<Runner>($"/api/runners/{ownerId}", ct))!.Status);
            // Public links work for signed-in runners, but do not turn the feed into a global directory.
            Assert.Empty((await viewer.GetFromJsonAsync<FeedPage>("/api/feed", ct))!.Items);
            Assert.Equal(HttpStatusCode.BadRequest, (await owner.PutAsJsonAsync($"/api/activities/{activityId}", update with { privacy = "invalid" }, ct)).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await owner.PutAsJsonAsync($"/api/activities/{activityId}", update with { privacy = "private" }, ct)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await viewer.GetAsync($"/api/activities/{activityId}", ct)).StatusCode);
            // Incoming rejection and outgoing cancellation both remove pending requests.
            await viewer.PostAsync($"/api/following/{ownerId}", null, ct);
            await owner.DeleteAsync($"/api/followers/{viewerId}", ct);
            Assert.Empty((await viewer.GetFromJsonAsync<FollowLists>("/api/follows", ct))!.Following);
            await viewer.PostAsync($"/api/following/{ownerId}", null, ct);
            await viewer.DeleteAsync($"/api/following/{ownerId}", ct);
            Assert.Empty((await owner.GetFromJsonAsync<FollowLists>("/api/follows", ct))!.Followers);
            // A pending request shows when the requester joined, since names are free text.
            await viewer.PostAsync($"/api/following/{ownerId}", null, ct);
            Assert.NotNull(Assert.Single((await owner.GetFromJsonAsync<FollowLists>("/api/follows", ct))!.Followers).JoinedAt);
            // Blocking removes the request and hides new ones until the block is lifted; the requester still sees them as
            // pending, so the block is not revealed. Shared activities are closed to the blocked person, public ones too.
            Assert.Equal(HttpStatusCode.NotFound, (await owner.PutAsync($"/api/blocks/{Guid.NewGuid()}", null, ct)).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await owner.PutAsJsonAsync($"/api/activities/{activityId}", update, ct)).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await owner.PutAsync($"/api/blocks/{viewerId}", null, ct)).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await viewer.PostAsync($"/api/following/{ownerId}", null, ct)).StatusCode);
            var blocking = (await owner.GetFromJsonAsync<FollowLists>("/api/follows", ct))!;
            Assert.Empty(blocking.Followers);
            Assert.Equal(viewerId, Assert.Single(blocking.Blocked).Id);
            Assert.Equal(HttpStatusCode.NotFound, (await owner.PutAsync($"/api/followers/{viewerId}", null, ct)).StatusCode);
            var blocked = (await viewer.GetFromJsonAsync<FollowLists>("/api/follows", ct))!;
            Assert.Empty(blocked.Blocked);
            Assert.Equal("pending", Assert.Single(blocked.Following).Status);
            Assert.Equal("pending", (await viewer.GetFromJsonAsync<Runner>($"/api/runners/{ownerId}", ct))!.Status);
            Assert.Equal(HttpStatusCode.NotFound, (await viewer.GetAsync($"/api/activities/{activityId}", ct)).StatusCode);
            Assert.Empty((await viewer.GetFromJsonAsync<FeedPage>($"/api/runners/{ownerId}/activities", ct))!.Items);
            Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync($"/api/blocks/{viewerId}", ct)).StatusCode);
            Assert.Empty((await owner.GetFromJsonAsync<FollowLists>("/api/follows", ct))!.Followers);
            Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync($"/api/activities/{activityId}", ct)).StatusCode);
            await viewer.PostAsync($"/api/following/{ownerId}", null, ct);
            Assert.Single((await owner.GetFromJsonAsync<FollowLists>("/api/follows", ct))!.Followers);
        }
        finally
        {
            await conn.ExecuteAsync("delete from auth.users where email in (@ownerEmail, @viewerEmail)", new { ownerEmail, viewerEmail });
        }
    }

    // The warning is computed in the endpoint from the owner's contacts, so it is checked over HTTP.
    [Fact]
    public async Task Follow_request_with_a_look_alike_of_a_contacts_name_is_flagged()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var conn = await factory.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(ct);
        using var owner = factory.CreateClient();
        using var friend = factory.CreateClient();
        using var impostor = factory.CreateClient();
        using var stranger = factory.CreateClient();
        var tag = Guid.NewGuid().ToString("N");
        string[] emails = [$"owner-{tag}@example.com", $"friend-{tag}@example.com", $"impostor-{tag}@example.com", $"stranger-{tag}@example.com"];
        try
        {
            await TestSession.CreateRunnerAsync(factory, owner, conn, emails[0], "Owner", ct);
            await TestSession.CreateRunnerAsync(factory, friend, conn, emails[1], "Anna Svensson", ct);
            await TestSession.CreateRunnerAsync(factory, impostor, conn, emails[2], "\u0410nna  Svensson", ct);
            await TestSession.CreateRunnerAsync(factory, stranger, conn, emails[3], "Bertil", ct);
            var ownerId = (await owner.GetFromJsonAsync<Me>("/api/me", ct))!.Id;
            var friendId = (await friend.GetFromJsonAsync<Me>("/api/me", ct))!.Id;
            await owner.PostAsync($"/api/following/{friendId}", null, ct);
            await impostor.PostAsync($"/api/following/{ownerId}", null, ct);
            await stranger.PostAsync($"/api/following/{ownerId}", null, ct);
            var requests = (await owner.GetFromJsonAsync<FollowLists>("/api/follows", ct))!.Followers.ToDictionary(r => r.DisplayName);
            Assert.Equal("Anna Svensson", requests["\u0410nna  Svensson"].SimilarTo);
            Assert.Null(requests["Bertil"].SimilarTo);
        }
        finally { await conn.ExecuteAsync("delete from auth.users where email = any(@emails)", new { emails }); }
    }

    // The change rule lives in the endpoint's upsert, and the previous name is read through the runner endpoint.
    [Fact]
    public async Task Name_changes_show_the_previous_name_for_30_days_and_are_limited_to_one_a_week()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var conn = await factory.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(ct);
        using var runner = factory.CreateClient();
        using var viewer = factory.CreateClient();
        var tag = Guid.NewGuid().ToString("N");
        string[] emails = [$"rename-{tag}@example.com", $"rename-viewer-{tag}@example.com"];
        try
        {
            await TestSession.CreateRunnerAsync(factory, runner, conn, emails[0], "Bertil", ct);
            await TestSession.CreateRunnerAsync(factory, viewer, conn, emails[1], "Viewer", ct);
            var id = (await runner.GetFromJsonAsync<Me>("/api/me", ct))!.Id;
            Task<Runner?> Seen() => viewer.GetFromJsonAsync<Runner>($"/api/runners/{id}", ct);
            Task<HttpResponseMessage> Rename(string name) => runner.PutAsJsonAsync("/api/me", new { displayName = name }, ct);

            Assert.Null((await Seen())!.PreviousName);
            Assert.Equal(HttpStatusCode.OK, (await Rename("Anna")).StatusCode);
            Assert.Equal(("Anna", "Bertil"), ((await Seen())!.DisplayName, (await Seen())!.PreviousName));
            Assert.Equal(HttpStatusCode.OK, (await Rename("Anna")).StatusCode); // saving the same name is not a change
            using (var again = await Rename("Cecilia"))
            {
                Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
                Assert.Equal("nameChangedRecently", (await again.Content.ReadFromJsonAsync<ApiError>(ct))!.Code);
            }
            await conn.ExecuteAsync("update users set display_name_changed_at = now() - interval '8 days' where id = @id", new { id });
            Assert.Equal(HttpStatusCode.OK, (await Rename("Cecilia")).StatusCode);
            Assert.Equal("Anna", (await Seen())!.PreviousName);
            await conn.ExecuteAsync("update users set display_name_changed_at = now() - interval '31 days' where id = @id", new { id });
            Assert.Null((await Seen())!.PreviousName);
        }
        finally { await conn.ExecuteAsync("delete from auth.users where email = any(@emails)", new { emails }); }
    }

    [Fact]
    public async Task Feed_query_pages_equal_timestamps_and_survives_deleted_cursor()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var conn = await factory.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(ct);
        var email = $"feed-page-{Guid.NewGuid():N}@example.com";
        try
        {
            var userId = Guid.NewGuid();
            await conn.ExecuteAsync("insert into auth.users (id, email) values (@userId, @email); insert into users (id, display_name) values (@userId, 'Pagination runner')", new { userId, email });
            await conn.ExecuteAsync("""
                insert into activities (user_id, source, started_at, duration_s, distance_m)
                select @userId, 'manual', '2026-10-01T12:00:00Z'::timestamptz, 1800, 5000 from generate_series(1, 26)
                """, new { userId });
            var first = await SocialEndpoints.ReadFeedAsync(conn, userId);
            Assert.Equal(25, first.Items.Count);
            Assert.NotNull(first.NextCursor);
            await conn.ExecuteAsync("delete from activities where id = @id", new { first.NextCursor.Id });
            var cursor = first.NextCursor;
            var second = await SocialEndpoints.ReadFeedAsync(conn, userId, new DateTimeOffset(cursor.StartedAt), cursor.Id);
            var profilePage = await SocialEndpoints.ReadFeedAsync(conn, userId, new DateTimeOffset(cursor.StartedAt), cursor.Id, userId);
            Assert.Equal(second.Items, profilePage.Items);
            Assert.Single(second.Items);
            Assert.Null(second.NextCursor);
            Assert.DoesNotContain(second.Items[0].Id, first.Items.Select(a => a.Id));
        }
        finally { await conn.ExecuteAsync("delete from auth.users where email = @email", new { email }); }
    }

    [Fact]
    public async Task Follow_requests_are_rate_limited_per_user()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var conn = await factory.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(ct);
        using var requester = factory.CreateClient();
        var email = $"follow-limit-{Guid.NewGuid():N}@example.com";
        try
        {
            await TestSession.CreateRunnerAsync(factory, requester, conn, email, "Requester", ct);
            for (var i = 0; i < 20; i++)
                Assert.Equal(HttpStatusCode.NotFound, (await requester.PostAsync($"/api/following/{Guid.NewGuid()}", null, ct)).StatusCode);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await requester.PostAsync($"/api/following/{Guid.NewGuid()}", null, ct)).StatusCode);
        }
        finally
        {
            await conn.ExecuteAsync("delete from auth.users where email = @email", new { email });
        }
    }
}
