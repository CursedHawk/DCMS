using Dcms.ContentApi.Delivery;
using YamlDotNet.RepresentationModel;

namespace Dcms.IntegrationTests.Cms;

public sealed class YamlConverterTests
{
    /// <summary>OpenAPI wants a version and response codes as text; unquoted, a reader takes them for numbers.</summary>
    [Fact]
    public void Text_that_looks_like_a_number_or_a_boolean_is_quoted()
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(YamlConverter.JsonToYaml(
            """{"version":"1.0","flag":"true","none":"null","code":"0123","title":"Acme","n":5,"on":true,"responses":{"200":"ok"}}""")));
        var root = (YamlMappingNode)yaml.Documents[0].RootNode;
        bool Plain(string key) => ((YamlScalarNode)root[key]).Style == YamlDotNet.Core.ScalarStyle.Plain;
        new[] { "version", "flag", "none", "code" }.Where(Plain).Should().BeEmpty();
        new[] { "title", "n", "on" }.Where(Plain).Should().HaveCount(3);
        ((YamlMappingNode)root["responses"]).Children.Keys.Single().Should().BeOfType<YamlScalarNode>()
            .Which.Style.Should().NotBe(YamlDotNet.Core.ScalarStyle.Plain);
    }
}
