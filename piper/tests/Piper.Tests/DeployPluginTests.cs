using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Piper.Plugins;
using Piper.Text;

namespace Piper.Tests;

/// <summary>
/// The deploy plugin (plugins/Piper.Plugins.Deploy): a `deploy` declaration, from which a build writes the Kubernetes
/// manifest beside it (the editor, checking, never does), and what's reported when it's written wrong. apps/stock,
/// apps/grid and apps/orders have theirs made so.
/// </summary>
public class DeployPluginTests
{
    private static readonly Lazy<ImmutableArray<IPiperPlugin>> Plugins = new(() =>
    {
        var (plugins, errors) = PluginLoader.Load(PluginsDirectory(), ["Piper.Plugins.Deploy/bin/plugin/Piper.Plugins.Deploy.dll"]);
        Assert.Empty(errors);
        return plugins;
    });

    private static string PluginsDirectory([CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "plugins"));

    private static CompilationResult CompileIn(string folder, string text, WireShapeMode mode)
    {
        var path = Path.Combine(folder, "deploy.piper");
        File.WriteAllText(path, text);
        return Compilation.Compile([new SourceText(text, path)], new CompilationOptions { Plugins = Plugins.Value, WireShapes = mode });
    }

    private const string Shop = """
        fn Main() {}

        deploy Shop to "k8s/shop.yaml" {
            image "example.azurecr.io/shop:3";
            postgres "shop-db" database "shop";
            role api {
                replicas 2;
                args "--host", pod.ip, "--port", 8000;
                port http 8080 public 80;
                port actors 8000 service;
                health "/healthz" ready "/ready";
                env Shop__Connection = secret "shop-db" "connection";
                env Shop__Name = pod.name;
                stopping 1 minute;
                resources cpu "250m" memory "128Mi" limit memory "256Mi";
            }
            role ledger {
                recreate;
                volume data "/data" size "2Gi";
            }
        }
        """;

    [Fact]
    public void A_build_writes_the_manifest_and_the_editor_doesnt()
    {
        var folder = Directory.CreateTempSubdirectory("piper-deploy").FullName;
        try
        {
            var manifest = Path.Combine(folder, "k8s", "shop.yaml");
            Assert.True(CompileIn(folder, Shop, WireShapeMode.Check).Success);
            Assert.False(File.Exists(manifest));

            Assert.True(CompileIn(folder, Shop, WireShapeMode.Record).Success);
            var yaml = File.ReadAllText(manifest).ReplaceLineEndings("\n");
            Assert.StartsWith("# Made by the deploy plugin from `deploy Shop` in deploy.piper", yaml);
            string[] expected =
            [
                // The database: its Secret, Service and StatefulSet.
                "kind: Secret\nmetadata:\n  name: shop-db\n",
                "connection: \"Host=shop-db;Database=shop;Username=shop;Password=change-me\"",
                "kind: StatefulSet\nmetadata:\n  name: shop-db\n",
                // The public port behind a LoadBalancer named as the app, the service port behind one named as the role.
                "kind: Service\nmetadata:\n  name: shop\n",
                "  type: LoadBalancer\n",
                "    - name: http\n      port: 80\n      targetPort: http\n",
                "kind: Service\nmetadata:\n  name: shop-api\n",
                "    - name: actors\n      port: 8000\n      targetPort: actors\n",
                // The role, its arguments (the pod's IP from the downward API), settings and probes.
                "kind: Deployment\nmetadata:\n  name: shop-api\nspec:\n  replicas: 2\n",
                "      terminationGracePeriodSeconds: 60\n",
                "          image: example.azurecr.io/shop:3\n",
                "            - --host\n            - $(POD_IP)\n            - --port\n            - \"8000\"\n",
                "            - name: POD_IP\n              valueFrom:\n                fieldRef:\n                  fieldPath: status.podIP\n",
                "            - name: POD_NAME\n              valueFrom:\n                fieldRef:\n                  fieldPath: metadata.name\n",
                "            - name: Shop__Connection\n              valueFrom:\n                secretKeyRef:\n                  name: shop-db\n                  key: connection\n",
                "            - name: Shop__Name\n              value: $(POD_NAME)\n",
                "          readinessProbe:\n            httpGet:\n              path: /ready\n              port: http\n",
                "          livenessProbe:\n            httpGet:\n              path: /healthz\n              port: http\n",
                "            requests:\n              cpu: \"250m\"\n              memory: \"128Mi\"\n            limits:\n              memory: \"256Mi\"\n",
                // The other role: one pod at a time, with its volume.
                "kind: PersistentVolumeClaim\nmetadata:\n  name: shop-ledger-data\n",
                "      storage: 2Gi\n",
                "  name: shop-ledger\nspec:\n  replicas: 1\n  strategy:\n    type: Recreate\n",
                "          volumeMounts:\n            - name: data\n              mountPath: /data\n      volumes:\n        - name: data\n          persistentVolumeClaim:\n            claimName: shop-ledger-data\n",
            ];
            foreach (var part in expected)
                Assert.True(yaml.Contains(part), $"Missing:\n{part}\nfrom:\n{yaml}");

            // Built again unchanged: the file's left alone.
            var written = File.GetLastWriteTimeUtc(manifest);
            Assert.True(CompileIn(folder, Shop, WireShapeMode.Record).Success);
            Assert.Equal(written, File.GetLastWriteTimeUtc(manifest));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>The deploy plugin with the web and hosting plugins, for roles that `runs` a server or host.</summary>
    private static readonly Lazy<(ImmutableArray<IPiperPlugin> Plugins, ProgramReferences References)> WithServers = new(() =>
    {
        var (plugins, errors) = PluginLoader.Load(PluginsDirectory(),
        [
            "Piper.Plugins.Deploy/bin/plugin/Piper.Plugins.Deploy.dll",
            "Piper.Plugins.Web/bin/plugin/Piper.Plugins.Web.dll",
            "Piper.Plugins.Hosting/bin/plugin/Piper.Plugins.Hosting.dll",
        ]);
        Assert.Empty(errors);
        var (references, referenceErrors) = ProgramReferences.Resolve(
            Path.GetTempPath(), ImmutableDictionary<string, string>.Empty, ["Microsoft.AspNetCore.App"], [.. plugins.SelectMany(PluginLoader.References)]);
        Assert.Empty(referenceErrors);
        return (plugins, references);
    });

    private static CompilationResult CompileWithServers(string text, string path = "main.piper", WireShapeMode mode = WireShapeMode.Check) =>
        Compilation.Compile([new SourceText(text, path)],
            new CompilationOptions { Plugins = WithServers.Value.Plugins, References = WithServers.Value.References, WireShapes = mode });

    private const string Servers = """
        fn Main() {}
        endpoints Api { get "/" () => "hi"; }
        server Shop {
            endpoints Api;
            health "/healthz" ready "/ready";
            drain 5 seconds;
            shutdown 20 seconds;
        }
        host Worker {
            worker () => {};
            shutdown 4 seconds;
        }
        server Bare(seconds: int) {
            endpoints Api;
            shutdown seconds seconds;
        }

        """;

    /// <summary>
    /// A role that `runs` a server takes its probes from the server's `health`, and its grace period from its drain and
    /// shutdown, with 5 seconds to exit: written once, in the program. A host has no probes.
    /// </summary>
    [Fact]
    public void A_role_takes_its_probes_and_grace_period_from_the_server_it_runs()
    {
        var folder = Directory.CreateTempSubdirectory("piper-deploy-runs").FullName;
        try
        {
            var text = Servers + """
                deploy Shop to "shop.yaml" {
                    role api runs Shop {
                        replicas 2;
                        port http 8080 public 80;
                    }
                    role worker runs Worker {
                        port actors 8000;
                    }
                }
                """;
            var path = Path.Combine(folder, "deploy.piper");
            File.WriteAllText(path, text);
            var result = CompileWithServers(text, path, WireShapeMode.Record);
            Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
            Assert.Empty(result.Diagnostics);
            var yaml = File.ReadAllText(Path.Combine(folder, "shop.yaml")).ReplaceLineEndings("\n");
            var api = yaml[yaml.IndexOf("name: shop-api\nspec:", StringComparison.Ordinal)..yaml.IndexOf("name: shop-worker\nspec:", StringComparison.Ordinal)];
            var worker = yaml[yaml.IndexOf("name: shop-worker\nspec:", StringComparison.Ordinal)..];
            Assert.Contains("      terminationGracePeriodSeconds: 30\n", api);   // 5 + 20 + 5
            Assert.Contains("          readinessProbe:\n            httpGet:\n              path: /ready\n              port: http\n", api);
            Assert.Contains("          livenessProbe:\n            httpGet:\n              path: /healthz\n              port: http\n", api);
            Assert.Contains("      terminationGracePeriodSeconds: 9\n", worker);  // 4 + 5
            Assert.DoesNotContain("Probe", worker);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Theory]
    [InlineData("role a runs Nope { }", "Nope", "There's no server or host called 'Nope' for a to run", true)]
    [InlineData("role a runs Shop { health \"/live\"; }", "health", "a's probes come from Shop's 'health' clause", true)]
    [InlineData("role a runs Shop { stopping 20 seconds; }", "stopping", "it needs 30 seconds (a drain of 5, a shutdown of 20, and 5 to exit)", true)]
    [InlineData("role a runs Bare { }", "Bare", "How long Bare takes to stop can't be worked out", false)]
    [InlineData("role a runs Bare { port http 8080 public; stopping 40 seconds; }", "Bare", "Bare takes requests through a Service, but doesn't drain", false)]
    public void Mistakes_in_a_role_that_runs_a_server_are_reported(string role, string at, string message, bool isError)
    {
        var text = Servers + $"deploy D {{ {role} }}";
        var diagnostic = Assert.Single(CompileWithServers(text).Diagnostics, d => d.Message.Contains(message));
        Assert.Equal(isError ? Piper.Diagnostics.DiagnosticSeverity.Error : Piper.Diagnostics.DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Equal(text.IndexOf(at, text.IndexOf("deploy D", StringComparison.Ordinal), StringComparison.Ordinal), diagnostic.Span.Start);
    }

    [Theory]
    [InlineData("deploy D { role a { replica 2; } }", "replica", "'replica' isn't part of a role")]
    [InlineData("deploy D { service a; }", "service", "Expected 'role', 'postgres' or 'image'")]
    [InlineData("deploy D { role a { port http 80 public; } role b { port http 81 public; } }", "D", "Only one role can have public ports")]
    [InlineData("deploy D { role a { replicas 2; volume data \"/data\" size \"1Gi\"; } }", "a {", "a has a volume, which one pod at a time can mount, but 2 replicas")]
    [InlineData("deploy D { role a { args 1 + 2; } }", "1 + 2", "Expected a string, a number, `pod.ip`, `pod.name`")]
    public void Mistakes_in_a_deployment_are_reported(string deployment, string at, string message)
    {
        var text = "fn Main() {}\n" + deployment;
        var result = Compilation.Compile([new SourceText(text, "main.piper")], new CompilationOptions { Plugins = Plugins.Value });
        var error = Assert.Single(result.Diagnostics, d => d.Message.Contains(message));
        Assert.Equal(text.IndexOf(at, text.IndexOf("deploy", StringComparison.Ordinal), StringComparison.Ordinal), error.Span.Start);
    }
}
