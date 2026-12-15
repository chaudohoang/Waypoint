using System.Text.Json;
using System.Text.Json.Nodes;

namespace Waypoint.Tests;

public class CommunityCatalogueTests
{
    static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Catalogue", name + ".json"));

    [Fact]
    public void Reads_root_and_collection_releases_without_merging_publishers()
    {
        var snapshot = CommunityCatalogue.Parse(Fixture("catalogue"));
        Assert.Equal(DateTimeOffset.Parse("2026-12-14T12:00:00Z"), snapshot.GeneratedUtc);
        Assert.Equal(3, snapshot.Mods.Count);
        var root = snapshot.Mods[0];
        Assert.Equal(("sample-author/Orchard", 101L, 51L, 201L, 301L, new string('a', 64)),
            (root.Source.Key, root.RepositoryId, root.OwnerId, root.ReleaseId, root.AssetId, root.Sha256));
        Assert.Equal("", root.Listing.Path);
        Assert.False(root.Listing.IsProject);
        Assert.Equal("orchard-v1.0.0", root.Tag);
        Assert.Equal("orchard-1.0.0.zip", root.ZipName);
        Assert.Equal("Game", Assert.Single(root.Listing.Depends));
        Assert.Equal(root.Listing.Id, snapshot.Mods[2].Listing.Id);
        Assert.NotEqual(root.RepositoryId, snapshot.Mods[2].RepositoryId);
        var winter = snapshot.Mods[1].Listing;
        Assert.True(winter.Listed && winter.IsProject && winter.HasSettings);
        Assert.Equal("mods/winter", winter.Path);
        Assert.False(ClientCompatibility.Fits(winter.ClientVersions, ReleaseVersion.Parse("0.8.0-beta")));
    }

    [Fact]
    public void Requires_every_v1_field_and_tolerates_new_display_metadata()
    {
        var snapshot = JsonNode.Parse(Fixture("catalogue"))!.AsObject();
        var first = snapshot["mods"]![0]!.AsObject();
        foreach (var target in new[] { snapshot, first })
        {
            foreach (var field in target.ToArray())
            {
                target.Remove(field.Key);
                Assert.ThrowsAny<JsonException>(() => CommunityCatalogue.Parse(snapshot.ToJsonString()));
                target.Add(field.Key, field.Value);
            }
        }
        first["categories"] = new JsonArray("Gameplay");
        Assert.Equal(3, CommunityCatalogue.Parse(snapshot.ToJsonString()).Mods.Count);
        snapshot["mods"]![2]!["ownerId"] = 88;
        Assert.ThrowsAny<JsonException>(() => CommunityCatalogue.Parse(snapshot.ToJsonString()));
    }

    [Fact]
    public void Allows_multiple_repositories_per_publisher_and_counts_unicode_scalars()
    {
        var snapshot = JsonNode.Parse(Fixture("catalogue"))!;
        var first = snapshot["mods"]![0]!;
        first["repository"] = "Sample-Team/Orchard";
        first["ownerId"] = 52;
        first["description"] = string.Concat(Enumerable.Repeat("\U0001F34E", 4096));
        Assert.Equal(3, CommunityCatalogue.Parse(snapshot.ToJsonString()).Mods.Count);
        first["description"] = first["description"]!.GetValue<string>() + "x";
        Assert.ThrowsAny<JsonException>(() => CommunityCatalogue.Parse(snapshot.ToJsonString()));
    }

    [Fact]
    public void Checks_property_encoding_and_depth_even_for_unknown_fields()
    {
        string Extra(string field) => "{" + field + "," + Fixture("catalogue")[1..];
        string Nested(int n) => Extra("\"extra\":" + new string('[', n) + new string(']', n));
        Assert.Equal(3, CommunityCatalogue.Parse(Nested(63)).Mods.Count);
        Assert.ThrowsAny<JsonException>(() => CommunityCatalogue.Parse(Nested(64)));
        Assert.ThrowsAny<JsonException>(() => CommunityCatalogue.Parse(Extra("\"\\ud800\":1")));
        Assert.ThrowsAny<JsonException>(() => CommunityCatalogue.Parse(Extra("\"\\u0076ersion\":1")));
    }

    [Theory]
    [InlineData("\"\\ud800\"")]
    [InlineData("{\"nested\":1,\"nested\":2}")]
    [InlineData("NaN")]
    public void Rejects_malformed_extension_data(string value)
    {
        var data = "{\"extra\":" + value + "," + Fixture("catalogue")[1..];
        Assert.ThrowsAny<JsonException>(() => CommunityCatalogue.Parse(data));
    }

    [Fact]
    public void Rejects_invalid_snapshots_including_shared_contract_cases()
    {
        var data = Fixture("catalogue");
        foreach (var test in JsonNode.Parse(Fixture("rejections"))!.AsArray())
        {
            var snapshot = JsonNode.Parse(data)!;
            var target = test!["root"]!.GetValue<bool>() ? snapshot : snapshot["mods"]![0]!;
            target[test["field"]!.GetValue<string>()] = test["value"]?.DeepClone();
            Assert.ThrowsAny<JsonException>(() => CommunityCatalogue.Parse(snapshot.ToJsonString()));
        }
        var duplicate = JsonNode.Parse(data)!;
        var mods = duplicate["mods"]!.AsArray();
        mods.Add(mods[1]!.DeepClone());
        Assert.ThrowsAny<JsonException>(() => CommunityCatalogue.Parse(duplicate.ToJsonString()));
        Assert.ThrowsAny<JsonException>(() => CommunityCatalogue.Parse(data.Replace("\"version\": 1,", "\"version\": 1, \"version\": 1,")));
        Assert.ThrowsAny<JsonException>(() => CommunityCatalogue.Parse(data[..^5]));
    }
}
