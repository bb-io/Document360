using System.Reflection;
using Apps.Document360.Constants;
using Apps.Document360.Events;
using Apps.Document360.Models.Polling;
using Blackbird.Applications.SDK.Blueprints;
using Blackbird.Applications.SDK.Blueprints.Interfaces.CMS;
using Blackbird.Applications.Sdk.Common;
using Blackbird.Applications.Sdk.Common.Authentication;
using Blackbird.Applications.Sdk.Common.Invocation;
using Blackbird.Applications.Sdk.Common.Polling;
using Tests.Document360.Base;

namespace Tests.Document360.Events;

[TestClass]
public class MultiflightEventsTests
{
    private static InvocationContext CreateContext(FakeApiServer server) => new()
    {
        AuthenticationCredentialsProviders =
        [
            new AuthenticationCredentialsProvider(CredsNames.ApiToken, "token"),
            new AuthenticationCredentialsProvider(CredsNames.BaseUrl, server.Url)
        ]
    };

    private static IEnumerable<object[]> PollingEventMethods => typeof(ArticlePollingList).Assembly.GetTypes()
        .SelectMany(type => type.GetMethods())
        .Where(method => method.GetCustomAttribute<PollingEventAttribute>() is not null)
        .Select(method => new object[] { method.DeclaringType!, method.Name });

    [TestMethod]
    [DynamicData(nameof(PollingEventMethods))]
    public void PollingEvent_StartsOneFlightPerItem(Type eventList, string methodName)
    {
        var method = eventList.GetMethod(methodName)!;
        var outputType = GetOutputType(method);

        Assert.IsNotNull(method.GetCustomAttribute<MultipleEventsAttribute>());
        Assert.IsTrue(outputType.IsGenericType && outputType.GetGenericTypeDefinition() == typeof(List<>), $"Output is {outputType.Name}");
    }

    [TestMethod]
    [DynamicData(nameof(PollingEventMethods))]
    public async Task PollingEvent_FirstPoll_OnlyStoresBaseline(Type eventList, string methodName)
    {
        using var server = new FakeApiServer(_ => """{"success":true,"data":[]}""");
        var method = eventList.GetMethod(methodName)!;
        var arguments = method.GetParameters().Select(p => Activator.CreateInstance(p.ParameterType)).ToArray();

        dynamic poll = method.Invoke(Activator.CreateInstance(eventList, CreateContext(server)), arguments)!;
        var response = await poll;

        Assert.IsFalse((bool)response.FlyBird);
        Assert.IsNotNull((object?)response.Memory);
    }

    [TestMethod]
    public void BlueprintEvent_ReturnsSingleContentItems()
    {
        var method = typeof(ArticlePollingList).GetMethod(nameof(ArticlePollingList.OnArticlesPublished))!;
        var blueprint = method.GetCustomAttributesData().Single(x => x.AttributeType == typeof(BlueprintEventDefinitionAttribute));

        Assert.AreEqual(BlueprintEvent.ContentCreatedOrUpdated, (BlueprintEvent)blueprint.ConstructorArguments.Single().Value!);
        Assert.IsTrue(typeof(IDownloadContentInput).IsAssignableFrom(GetOutputType(method).GetGenericArguments().Single()));
    }

    [TestMethod]
    public async Task OnArticlesCreated_KeepsLanguagesAndRemovesDuplicates()
    {
        using var server = new FakeApiServer(_ => """
            {"success":true,"data":[
                {"id":"a1","language_code":"en","title":"Title","slug":"slug","url":"https://example.com/a1","status":3,
                 "translation_option":1,"created_at":"2026-01-01T10:05:00Z","modified_at":"2026-01-01T10:06:00Z"},
                {"id":"a1","language_code":"en","created_at":"2026-01-01T10:05:00Z"},
                {"id":"a1","language_code":"fr","created_at":"2026-01-01T10:05:00Z"},
                {"id":"a2","language_code":"en","created_at":"2025-01-01T10:05:00Z"}
            ]}
            """);
        var request = new PollingEventRequest<PollingMemory>
        {
            Memory = new PollingMemory { LastPollingTime = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc) }
        };

        var response = await new ArticlePollingList(CreateContext(server)).OnArticlesCreated(request, new ArticlesCreatedFilter { WorkspaceId = "workspace" });

        Assert.IsTrue(response.FlyBird);
        CollectionAssert.AreEqual(new[] { ("a1", "en"), ("a1", "fr") }, response.Result!.Select(article => (article.ContentId, article.Locale)).ToArray());

        var article = response.Result![0];
        Assert.AreEqual("workspace", article.WorkspaceId);
        Assert.AreEqual("Title", article.Title);
        Assert.AreEqual("slug", article.Slug);
        Assert.AreEqual("https://example.com/a1", article.ArticleUrl);
        Assert.AreNotEqual(string.Empty, article.Status);
        Assert.AreNotEqual(string.Empty, article.TranslationStatus);
        Assert.IsNotNull(article.CreatedAt);
        Assert.IsNotNull(article.ModifiedAt);
    }

    [TestMethod]
    public async Task OnArticlesPublished_OnlyNewlyLiveArticlesStartFlights()
    {
        using var server = new FakeApiServer(_ => """
            {"success":true,"data":[
                {"id":"unchanged","language_code":"en","public_version":1},
                {"id":"newer","language_code":"en","public_version":2},
                {"id":"draft","language_code":"en","public_version":0}
            ]}
            """);
        var request = new PollingEventRequest<PublishedVersionsMemory>
        {
            Memory = new PublishedVersionsMemory { PublishedVersions = new Dictionary<string, int> { ["unchanged"] = 1, ["newer"] = 1 } }
        };

        var events = new ArticlePollingList(CreateContext(server));
        var filter = new ArticlesPublishedFilter { WorkspaceId = "workspace" };
        var response = await events.OnArticlesPublished(request, filter);
        var nextResponse = await events.OnArticlesPublished(new PollingEventRequest<PublishedVersionsMemory> { Memory = response.Memory }, filter);

        Assert.AreEqual("newer", response.Result!.Single().ContentId);
        Assert.IsFalse(nextResponse.FlyBird);
    }

    private static Type GetOutputType(MethodInfo method) =>
        method.ReturnType.GetGenericArguments().Single().GetGenericArguments().Last();
}
