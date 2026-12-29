using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Plugin.Docker;

namespace Qodalis.Server.Tests.Docker;

/// <summary>
/// The pure functions of creating and editing containers (the first <c>describe</c> blocks of Node's
/// <c>docker-containers.test.ts</c>): the ContainerSpec rules, the bind mount rules, the options of <c>docker run</c>,
/// the engine mapping, the canonical form, masking and the inverse of the mapping.
/// </summary>
public sealed class DockerContainersSpecTests
{
    private static ContainerSpec V(string json) => DockerContainers.Validate(JsonNode.Parse(json));
    private static JsonObject VJ(string json) => V(json).ToJson();
    private static ContainerSpec V(object value) => DockerContainers.Validate(JsonSerializer.SerializeToNode(value));

    private static void Bad(JsonNode? spec, string text)
    {
        var ex = Assert.Throws<DockerEngineException>(() => DockerContainers.Validate(spec));
        Assert.Equal(400, ex.Status);
        Assert.True(ex.Message.Contains(text, StringComparison.Ordinal), $"{spec?.ToJsonString()}: expected '{text}', got '{ex.Message}'");
    }

    private static void Bad(string json, string text) => Bad(JsonNode.Parse(json), text);

    private static void Bad(object value, string text) => Bad(JsonSerializer.SerializeToNode(value), text);

    private static double Num(JsonNode? node) => double.Parse(node!.ToJsonString(), CultureInfo.InvariantCulture);

    private static void Throws(Action action, string text)
    {
        var ex = Assert.Throws<DockerEngineException>(action);
        Assert.True(ex.Message.Contains(text, StringComparison.Ordinal), $"expected '{text}', got '{ex.Message}'");
    }

    // ---------------------------------------------------------------------------------------------------------------
    // ContainerSpec validation

    [Fact]
    public void Validation_NeedsAnObjectWithAnImage_UnknownFieldsAre400()
    {
        Bad((JsonNode?)null, "spec must be an object");
        Bad("[]", "spec must be an object");
        Bad("{}", "image is required");
        Bad("""{"image":"a","colour":"red"}""", "unknown field colour");
        Bad("""{"image":"a","ports":[{"private":80,"extra":1}]}""", "unknown field ports[0].extra");
        J.Eq("""{"image":"nginx"}""", VJ("""{"image":"nginx"}"""));
    }

    [Fact]
    public void Validation_NullCountsAsMissing() =>
        J.Eq("""{"image":"nginx"}""", VJ("""{"image":"nginx","name":null,"command":null,"memoryBytes":null}"""));

    [Fact]
    public void Validation_Image_1To255Characters_NoWhitespace()
    {
        Bad("""{"image":""}""", "image must be an image name");
        Bad("""{"image":"a b"}""", "image must be an image name");
        Bad(new { image = new string('a', 256) }, "image must be an image name");
        Bad("""{"image":5}""", "image must be an image name");
        Assert.Equal(255, V(new { image = new string('a', 255) }).Image.Length);
    }

    [Fact]
    public void Validation_Name_Matches_AlphanumericStart_UpTo128()
    {
        foreach (var name in new[] { "-x", "_x", "a b", "a/b", "", new string('a', 129) }) Bad(new { image = "a", name }, "name must start with a letter or digit");
        foreach (var name in new[] { "a", "A_b.c-1", new string('a', 128) }) Assert.Equal(name, V(new { image = "a", name }).Name);
    }

    [Fact]
    public void Validation_CommandAndEntrypointAreStringArrays_EmptyStringClearsTheEntrypoint_WorkdirIsAbsolute()
    {
        Bad("""{"image":"a","command":"ls"}""", "command must be an array of strings");
        Bad("""{"image":"a","command":[1]}""", "command[0] must be a string");
        Bad("""{"image":"a","workdir":"work"}""", "workdir must be an absolute path");
        Assert.Equal([""], V("""{"image":"a","entrypoint":[""]}""").Entrypoint);
    }

    [Fact]
    public void Validation_UserHostnameDomainname()
    {
        foreach (var user in new[] { "a b", ":x", "a:b:c" }) Bad(new { image = "a", user }, "user must be user or user:group");
        foreach (var user in new[] { "root", "1000:1000", "app:staff" }) Assert.Equal(user, V(new { image = "a", user }).User);
        Bad("""{"image":"a","hostname":"-bad"}""", "hostname must be a host name");
        Bad("""{"image":"a","domainname":"a b"}""", "domainname must be a domain name");
    }

    [Fact]
    public void Validation_Env_NameEqualsValue_200AtMost()
    {
        Bad("""{"image":"a","env":["NOVALUE"]}""", "env[0] must be NAME=value");
        Bad("""{"image":"a","env":["=x"]}""", "env[0] must be NAME=value");
        Bad("""{"image":"a","env":["1BAD=x"]}""", "env name 1BAD is invalid");
        Bad(new { image = "a", env = Enumerable.Range(0, 201).Select(i => $"A{i}=1").ToArray() }, "env has too many entries (200 at most)");
        Assert.Equal(["A=", "B=x=y"], V("""{"image":"a","env":["A=","B=x=y"]}""").Env);
        Assert.Equal(200, V(new { image = "a", env = Enumerable.Range(0, 200).Select(i => $"A{i}=1").ToArray() }).Env!.Count);
    }

    [Fact]
    public void Validation_Labels_Strings_100AtMost_ComposeLabelsAreReserved()
    {
        Bad("""{"image":"a","labels":{"a":1}}""", "labels must be an object of strings");
        Bad("""{"image":"a","labels":{"com.docker.compose.project":"x"}}""", "labels com.docker.compose.* are reserved");
        Bad(new { image = "a", labels = Enumerable.Range(0, 101).ToDictionary(i => $"k{i}", _ => "v") }, "labels has too many entries (100 at most)");
        J.Eq("""{"com.docker.composer":"ok","team":"x"}""", VJ("""{"image":"a","labels":{"com.docker.composer":"ok","team":"x"}}""")["labels"]);
    }

    [Fact]
    public void Validation_Ports_Private1To65535_Public0To65535_AnIpLiteral_TcpUdpSctp_100AtMost()
    {
        Bad("""{"image":"a","ports":[{}]}""", "ports[0].private is required");
        Bad("""{"image":"a","ports":[{"private":0}]}""", "ports[0].private must be a whole number from 1 to 65535");
        Bad("""{"image":"a","ports":[{"private":65536}]}""", "ports[0].private must be a whole number from 1 to 65535");
        Bad("""{"image":"a","ports":[{"private":80,"public":65536}]}""", "ports[0].public must be a whole number from 0 to 65535");
        Bad("""{"image":"a","ports":[{"private":80,"ip":"localhost"}]}""", "ports[0].ip must be an IP address");
        Bad("""{"image":"a","ports":[{"private":80,"type":"icmp"}]}""", "ports[0].type must be tcp, udp or sctp");
        Bad(new { image = "a", ports = Enumerable.Range(0, 101).Select(i => new { @private = i + 1 }).ToArray() }, "ports has too many entries (100 at most)");
        J.Eq("""[{"private":53,"public":0,"ip":"::1","type":"udp"}]""", VJ("""{"image":"a","ports":[{"private":53,"public":0,"ip":"::1","type":"udp"}]}""")["ports"]);
    }

    [Fact]
    public void Validation_Mounts_VolumeBindAndTmpfsRules_50AtMost_OneMountPerDestination()
    {
        Bad("""{"image":"a","mounts":[{"type":"nfs","destination":"/x"}]}""", "mounts[0].type must be volume, bind or tmpfs");
        Bad("""{"image":"a","mounts":[{"type":"volume","destination":"x"}]}""", "mounts[0].destination must be an absolute path");
        Bad("""{"image":"a","mounts":[{"type":"bind","destination":"/x"}]}""", "mounts[0].source is required for a bind mount");
        Bad("""{"image":"a","mounts":[{"type":"bind","source":"rel","destination":"/x"}]}""", "mounts[0].source must be an absolute path");
        Bad("""{"image":"a","mounts":[{"type":"tmpfs","source":"x","destination":"/x"}]}""", "mounts[0]: tmpfs mounts take no source");
        Bad("""{"image":"a","mounts":[{"type":"volume","source":"bad name","destination":"/x"}]}""", "mounts[0].source must be a volume name");
        Bad("""{"image":"a","mounts":[{"type":"volume","destination":"/x","tmpfsSizeBytes":1}]}""", "mounts[0].tmpfsSizeBytes only applies to tmpfs mounts");
        Bad("""{"image":"a","mounts":[{"type":"volume","destination":"/x"},{"type":"tmpfs","destination":"/x"}]}""", "more than one mount has destination /x");
        Bad(new { image = "a", mounts = Enumerable.Range(0, 51).Select(i => new { type = "volume", destination = $"/d{i}" }).ToArray() }, "mounts has too many entries (50 at most)");
        Assert.Equal(2, V("""{"image":"a","mounts":[{"type":"volume","destination":"/anon"},{"type":"tmpfs","destination":"/t","tmpfsSizeBytes":5,"readOnly":true}]}""").Mounts!.Count);
    }

    [Fact]
    public void Validation_NetworkModeAndNetworks_NetworksCannotBeSetWithHostNoneOrContainerStar()
    {
        Bad("""{"image":"a","networkMode":"a b"}""", "networkMode must be bridge");
        foreach (var networkMode in new[] { "host", "none", "container:web" })
            Bad(new { image = "a", networkMode, networks = new[] { new { name = "n" } } }, $"networks cannot be set with network mode {networkMode}");
        Bad("""{"image":"a","networkMode":"other","networks":[{"name":"n"}]}""", "networkMode other must be one of the networks");
        Bad("""{"image":"a","networks":[{"name":"n"},{"name":"n"}]}""", "network n is listed twice");
        Bad("""{"image":"a","networks":[{"name":"n","ipv4Address":"::1"}]}""", "networks[0].ipv4Address must be an IPv4 address");
        Bad("""{"image":"a","networks":[{"name":"n","ipv6Address":"1.2.3.4"}]}""", "networks[0].ipv6Address must be an IPv6 address");
        Assert.Equal("container:web", V("""{"image":"a","networkMode":"container:web"}""").NetworkMode);
        Assert.Equal(2, V("""{"image":"a","networkMode":"n","networks":[{"name":"m"},{"name":"n","aliases":["x"]}]}""").Networks!.Count);
    }

    [Fact]
    public void Validation_DnsAndExtraHosts()
    {
        Bad("""{"image":"a","dns":["dns.local"]}""", "dns[0] must be an IP address");
        Bad("""{"image":"a","extraHosts":["nocolon"]}""", "extraHosts[0] must be host:ip");
        Assert.Equal(2, V("""{"image":"a","dns":["1.1.1.1"],"dnsSearch":["a.b"],"dnsOptions":["ndots:1"],"extraHosts":["h:1.2.3.4","g:host-gateway"]}""").ExtraHosts!.Count);
    }

    [Fact]
    public void Validation_RestartPolicyAndMaxRetries_OnFailureOnly_0To100()
    {
        Bad("""{"image":"a","restartPolicy":"sometimes"}""", "restartPolicy must be no, always, unless-stopped or on-failure");
        Bad("""{"image":"a","maxRetries":3}""", "maxRetries only applies to restartPolicy on-failure");
        Bad("""{"image":"a","restartPolicy":"always","maxRetries":3}""", "maxRetries only applies to restartPolicy on-failure");
        Bad("""{"image":"a","restartPolicy":"on-failure","maxRetries":101}""", "maxRetries must be a whole number from 0 to 100");
        Assert.Equal(100, V("""{"image":"a","restartPolicy":"on-failure","maxRetries":100}""").MaxRetries);
    }

    [Fact]
    public void Validation_Resources_Memory0OrAtLeast6MB_Cpus0Or001To1024_SwapMinus1_Pids0OrMinus1()
    {
        Bad("""{"image":"a","memoryBytes":6291455}""", "memory must be at least 6 MB");
        Bad("""{"image":"a","memoryBytes":1.5}""", "memoryBytes must be a whole number");
        Bad("""{"image":"a","memoryBytes":-1}""", "memoryBytes must be a whole number");
        Assert.Equal(0, V("""{"image":"a","memoryBytes":0}""").MemoryBytes);
        Assert.Equal(6291456, V("""{"image":"a","memoryBytes":6291456}""").MemoryBytes);
        Bad("""{"image":"a","cpus":0.001}""", "cpus must be 0 (no limit) or a number from 0.01 to 1024");
        Bad("""{"image":"a","cpus":1025}""", "cpus must be 0 (no limit) or a number from 0.01 to 1024");
        foreach (var cpus in new[] { 0, 0.01, 1024 }) Assert.Equal(cpus, V(new { image = "a", cpus }).Cpus);
        Bad("""{"image":"a","memorySwapBytes":-2}""", "memorySwapBytes must be a whole number");
        var spec = V("""{"image":"a","memorySwapBytes":-1,"pidsLimit":-1,"memoryReservationBytes":0,"cpuShares":2,"shmSizeBytes":1}""");
        Assert.Equal((-1L, -1L), (spec.MemorySwapBytes, spec.PidsLimit));
        Bad("""{"image":"a","cpusetCpus":"a"}""", "cpusetCpus must be a list of CPUs");
        Bad("""{"image":"a","cpuShares":-1}""", "cpuShares must be a whole number");
        Assert.Equal("0-2,5", V("""{"image":"a","cpusetCpus":"0-2,5"}""").CpusetCpus);
    }

    [Fact]
    public void Validation_UlimitsHealthcheckStopSignalAndTimeout()
    {
        Bad("""{"image":"a","ulimits":[{"name":"NOFILE","soft":1,"hard":2}]}""", "ulimits[0].name must be a ulimit name");
        Bad("""{"image":"a","ulimits":[{"name":"nofile","soft":1}]}""", "ulimits[0].hard must be a whole number");
        Bad("""{"image":"a","healthcheck":{"test":["curl"]}}""", "healthcheck.test must start with NONE, CMD or CMD-SHELL");
        Bad("""{"image":"a","healthcheck":{"test":["CMD"]}}""", "healthcheck.test CMD needs a command");
        Bad("""{"image":"a","healthcheck":{"test":["CMD-SHELL","a","b"]}}""", "healthcheck.test CMD-SHELL takes one command line");
        Bad("""{"image":"a","healthcheck":{"test":["NONE","x"]}}""", "healthcheck.test NONE takes no arguments");
        Bad("""{"image":"a","healthcheck":{"test":["NONE"],"intervalSeconds":-1}}""", "healthcheck.intervalSeconds must be a number of seconds");
        Bad("""{"image":"a","healthcheck":{"test":["NONE"],"bogus":1}}""", "unknown field healthcheck.bogus");
        Assert.Equal(2, V("""{"image":"a","healthcheck":{"test":["CMD-SHELL","curl -f x"],"intervalSeconds":0.5,"timeoutSeconds":3,"startPeriodSeconds":10,"retries":2}}""").Healthcheck!.Retries);
        Bad("""{"image":"a","stopSignal":"term"}""", "stopSignal must be a signal name");
        Bad("""{"image":"a","stopTimeoutSeconds":2147483648}""", "stopTimeoutSeconds must be a whole number from 0 to 2147483647");
        Assert.Equal(2147483647, V("""{"image":"a","stopTimeoutSeconds":2147483647}""").StopTimeoutSeconds);
        var spec = V("""{"image":"a","stopSignal":"SIGQUIT","stopTimeoutSeconds":0}""");
        Assert.Equal(("SIGQUIT", 0L), (spec.StopSignal, spec.StopTimeoutSeconds));
    }

    [Fact]
    public void Validation_FlagsLogSysctlsCapabilitiesDevicesModesAndPlatform()
    {
        Bad("""{"image":"a","tty":"yes"}""", "tty must be true or false");
        Bad("""{"image":"a","logOptions":{"a":1}}""", "logOptions must be an object of strings");
        Bad("""{"image":"a","capAdd":["net admin"]}""", "capAdd[0] must be a capability name");
        Bad("""{"image":"a","devices":[{"host":"dev/x"}]}""", "devices[0].host must be an absolute path");
        Bad("""{"image":"a","devices":[{"host":"/dev/x","permissions":"rx"}]}""", "devices[0].permissions must be some of r, w and m");
        Bad("""{"image":"a","platform":"arm64"}""", "platform must be like linux/arm64");
        var spec = V("""{"image":"a","platform":"linux/arm64/v8","init":true,"readOnlyRootfs":true,"autoRemove":true,"privileged":false,"sysctls":{"net.x":"1"},"securityOpt":["seccomp=unconfined"],"pidMode":"host"}""");
        Assert.Equal((true, "host"), (spec.Init, spec.PidMode));
    }

    // ---------------------------------------------------------------------------------------------------------------
    // bind mount and privileged rules

    [Fact]
    public void BindRules_PathsAreNormalizedAsText_ThatClimbAboveRootIsRefused()
    {
        Assert.Equal("/srv/data/y", DockerContainers.NormalizeHostPath("/srv//data/./x/../y/"));
        Assert.Equal("/", DockerContainers.NormalizeHostPath("/"));
        Assert.Null(DockerContainers.NormalizeHostPath("/.."));
        Assert.Null(DockerContainers.NormalizeHostPath("/a/../.."));
        Assert.Null(DockerContainers.NormalizeHostPath("rel"));
    }

    [Fact]
    public void BindRules_ASourceIsAllowedWhenItIsAnAllowedFolderOrUnderOne_WholePathSegments()
    {
        string[] allowed = ["/srv", "/data/"];
        foreach (var ok in new[] { "/srv", "/srv/", "/srv/a/b", "/srv/a/../b", "/data/x" }) Assert.True(DockerContainers.BindAllowed(ok, allowed), ok);
        foreach (var no in new[] { "/srvx", "/srv/../etc", "/", "/dat", "/etc", "/..", "srv" }) Assert.False(DockerContainers.BindAllowed(no, allowed), no);
        Assert.True(DockerContainers.BindAllowed("/anything", ["/"]));
        Assert.False(DockerContainers.BindAllowed("/srv", []));
    }

    // ---------------------------------------------------------------------------------------------------------------
    // the options of docker run / create / update

    private static ParsedLine Parse(string line, bool update = false)
    {
        var verb = update ? "update" : "run";
        return DockerRunOptions.Parse(DockerRunOptions.WordsAfterVerb(QdValueHelpers.SplitShellWords($"docker {verb} {line}"), verb).Words, update);
    }

    [Fact]
    public void Options_SizesTakeBKMG_1024Based_DurationsMsSMH()
    {
        Assert.Equal([512d, 1024, 1024, 2097152, 1610612736, 10], new[] { "512", "1k", "1kb", "2m", "1.5g", "10b" }.Select(s => DockerRunOptions.ParseSize(s)).ToList());
        Assert.Equal(-1, DockerRunOptions.ParseSize("-1", true));
        Throws(() => DockerRunOptions.ParseSize("-1"), "invalid size -1");
        Throws(() => DockerRunOptions.ParseSize("x"), "invalid size x");
        Assert.Equal([0.5, 30, 120, 3600, 0], new[] { "500ms", "30s", "2m", "1h", "0" }.Select(DockerRunOptions.ParseDuration).ToList());
        Throws(() => DockerRunOptions.ParseDuration("5"), "invalid duration 5");
    }

    [Fact]
    public void Options_Publish_IpPublicPrivateProto_TheIPv6IpInBrackets()
    {
        J.Eq("""{"private":80}""", DockerRunOptions.ParsePublish("80"));
        J.Eq("""{"private":80,"public":8080}""", DockerRunOptions.ParsePublish("8080:80"));
        J.Eq("""{"private":80,"public":8080,"ip":"127.0.0.1","type":"udp"}""", DockerRunOptions.ParsePublish("127.0.0.1:8080:80/udp"));
        J.Eq("""{"private":80,"ip":"127.0.0.1"}""", DockerRunOptions.ParsePublish("127.0.0.1::80"));
        J.Eq("""{"private":80,"public":8080,"ip":"::1"}""", DockerRunOptions.ParsePublish("[::1]:8080:80"));
        foreach (var bad in new[] { "a:b", "1:2:3:4", "[::1", "8080-8090:80" }) Throws(() => DockerRunOptions.ParsePublish(bad), "invalid publish");
    }

    [Fact]
    public void Options_Volume_ASourceStartingWithSlashIsABind_ElseAVolume_DestinationAloneIsAnonymous()
    {
        J.Eq("""{"type":"volume","destination":"/data"}""", DockerRunOptions.ParseVolume("/data"));
        J.Eq("""{"type":"volume","source":"vol","destination":"/data"}""", DockerRunOptions.ParseVolume("vol:/data"));
        J.Eq("""{"type":"bind","source":"/srv/a","destination":"/data","readOnly":true}""", DockerRunOptions.ParseVolume("/srv/a:/data:ro"));
        J.Eq("""{"type":"volume","source":"vol","destination":"/data"}""", DockerRunOptions.ParseVolume("vol:/data:rw"));
        Throws(() => DockerRunOptions.ParseVolume("a:b:c:d"), "invalid volume");
        Throws(() => DockerRunOptions.ParseVolume("a:/b:z"), "unknown volume option z");
    }

    [Fact]
    public void Options_Mount_TypeSourceTargetReadonly()
    {
        J.Eq("""{"type":"bind","source":"/a","destination":"/b","readOnly":true}""", DockerRunOptions.ParseMount("type=bind,source=/a,target=/b,readonly"));
        J.Eq("""{"type":"volume","source":"v","destination":"/b"}""", DockerRunOptions.ParseMount("src=v,dst=/b"));
        J.Eq("""{"type":"tmpfs","destination":"/t","tmpfsSizeBytes":1048576}""", DockerRunOptions.ParseMount("type=tmpfs,target=/t,tmpfs-size=1m"));
        Throws(() => DockerRunOptions.ParseMount("type=bind,nope=1"), "unknown mount option nope");
    }

    [Fact]
    public void Options_Restart_NameColonN()
    {
        Assert.Equal(("always", (double?)null), DockerRunOptions.ParseRestart("always"));
        Assert.Equal(("on-failure", (double?)3), DockerRunOptions.ParseRestart("on-failure:3"));
        Throws(() => DockerRunOptions.ParseRestart("always:3"), "a retry count only applies");
        Throws(() => DockerRunOptions.ParseRestart("x"), "invalid restart policy x");
    }

    [Fact]
    public void Options_GoBeforeTheImage_AndEverythingAfterItIsTheCommand_FlagsIncluded()
    {
        var r = Parse("--name web -p 8080:80 nginx:1.27 nginx -g \"daemon off;\" --not-an-option -x");
        CJ.AssertHas(r.Spec, """{"name":"web","ports":[{"private":80,"public":8080}]}""");
        Assert.Equal(["nginx:1.27", "nginx", "-g", "daemon off;", "--not-an-option", "-x"], r.Positionals);
        Assert.Equal(["nginx", "--name", "x"], Parse("-- nginx --name x").Positionals);
    }

    [Fact]
    public void Options_NameEqualsValue_ShortClusters_PValue_QuotedValues()
    {
        var r = Parse("--name=web -dit -p8080:80 -e \"A=b c\" -l team=web alpine");
        CJ.AssertHas(r.Spec, """{"name":"web","tty":true,"openStdin":true,"ports":[{"private":80,"public":8080}],"env":["A=b c"],"labels":{"team":"web"}}""");
        Assert.Equal(["alpine"], r.Positionals);
    }

    [Fact]
    public void Options_EveryOptionOfTheContractMapsToItsSpecField()
    {
        var r = Parse(
            "--name n -p 1:2 -P -e A=1 -l a=b -v /h:/c:ro -v vol:/v --mount type=volume,source=m,target=/m --tmpfs /t:size=1m --network n1 --network-alias al --ip 10.0.0.2 --ip6 fd00::2 --dns 1.1.1.1 --dns-search s --dns-option o " +
            "--add-host h:1.2.3.4 --restart on-failure:2 -m 64m --memory-reservation 32m --memory-swap -1 --cpus 1.5 --cpu-shares 10 --cpuset-cpus 0-1 --pids-limit 5 --shm-size 1g --ulimit nofile=1:2 --ulimit core=3 " +
            "--health-cmd \"true\" --health-interval 5s --health-timeout 1s --health-start-period 2s --health-retries 4 --stop-signal SIGINT --stop-timeout 7 --init --read-only --rm --log-driver syslog --log-opt a=b --sysctl net.x=1 " +
            "--cap-add NET_ADMIN --cap-drop ALL --privileged --device /dev/a:/dev/b:r --security-opt x --pid host --ipc host --userns host --cgroupns host --platform linux/arm64 -w /w -u me -h host --domainname d.io --entrypoint sh -t -i -d --pull always img");
        Assert.Equal("always", r.Pull);
        Assert.Equal(["img"], r.Positionals);
        J.Eq("""
            {"name":"n","ports":[{"private":2,"public":1}],"publishAll":true,"env":["A=1"],"labels":{"a":"b"},
             "mounts":[{"type":"bind","source":"/h","destination":"/c","readOnly":true},{"type":"volume","source":"vol","destination":"/v"},{"type":"volume","source":"m","destination":"/m"},{"type":"tmpfs","destination":"/t","tmpfsSizeBytes":1048576}],
             "networks":[{"name":"n1","aliases":["al"],"ipv4Address":"10.0.0.2","ipv6Address":"fd00::2"}],"dns":["1.1.1.1"],"dnsSearch":["s"],"dnsOptions":["o"],"extraHosts":["h:1.2.3.4"],
             "restartPolicy":"on-failure","maxRetries":2,"memoryBytes":67108864,"memoryReservationBytes":33554432,"memorySwapBytes":-1,"cpus":1.5,"cpuShares":10,"cpusetCpus":"0-1","pidsLimit":5,"shmSizeBytes":1073741824,
             "ulimits":[{"name":"nofile","soft":1,"hard":2},{"name":"core","soft":3,"hard":3}],
             "healthcheck":{"test":["CMD-SHELL","true"],"intervalSeconds":5,"timeoutSeconds":1,"startPeriodSeconds":2,"retries":4},"stopSignal":"SIGINT","stopTimeoutSeconds":7,"init":true,"readOnlyRootfs":true,"autoRemove":true,
             "logDriver":"syslog","logOptions":{"a":"b"},"sysctls":{"net.x":"1"},"capAdd":["NET_ADMIN"],"capDrop":["ALL"],"privileged":true,"devices":[{"host":"/dev/a","container":"/dev/b","permissions":"r"}],"securityOpt":["x"],
             "pidMode":"host","ipcMode":"host","usernsMode":"host","cgroupnsMode":"host","platform":"linux/arm64","workdir":"/w","user":"me","hostname":"host","domainname":"d.io","entrypoint":["sh"],"tty":true,"openStdin":true}
            """, r.Spec);
    }

    [Fact]
    public void Options_Network_TheFirstIsTheModeOrTheFirstNetwork_NoHealthcheck()
    {
        J.Eq("""{"networkMode":"host"}""", Parse("--network host i").Spec);
        J.Eq("""{"networkMode":"bridge"}""", Parse("--network bridge i").Spec);
        J.Eq("""{"networks":[{"name":"a"},{"name":"b"}]}""", Parse("--network a --network b i").Spec);
        J.Eq("""{"healthcheck":{"test":["NONE"]}}""", Parse("--no-healthcheck i").Spec);
        Throws(() => Parse("--no-healthcheck --health-cmd x i"), "--no-healthcheck cannot be combined");
        Throws(() => Parse("--health-retries 3 i"), "the --health options need --health-cmd");
        Throws(() => Parse("--ip 10.0.0.1 i"), "need a network");
    }

    [Fact]
    public void Options_EnvFileUnknownOptionsMissingValuesAndBadNumbersAre400()
    {
        Throws(() => Parse("--env-file f i"), "--env-file is not supported");
        Throws(() => Parse("--bogus i"), "unknown option --bogus");
        Throws(() => Parse("-z i"), "unknown option -z");
        Throws(() => Parse("--name"), "option --name needs a value");
        Throws(() => Parse("--privileged=maybe i"), "option --privileged takes no value");
        Throws(() => Parse("--pull sometimes i"), "--pull must be missing, always or never");
        Throws(() => Parse("--cpus fast i"), "--cpus must be a number");
        Throws(() => Parse("--pids-limit 1.5 i"), "--pids-limit must be a whole number");
    }

    [Fact]
    public void Options_DockerUpdateHasOnlyTheInPlaceOptions()
    {
        var r = Parse("--memory 512m toolbox --restart always --cpus 2", true);
        J.Eq("""{"memoryBytes":536870912,"restartPolicy":"always","cpus":2}""", r.Spec);
        Assert.Equal(["toolbox"], r.Positionals);
        Assert.Equal(3, r.Options);
        Throws(() => Parse("--name x toolbox", true), "unknown option --name");
        Throws(() => Parse("-p 1:2 toolbox", true), "unknown option -p");
    }

    [Fact]
    public void Options_TheHostBeforeTheVerbIsReadFromTheRawLine()
    {
        var a = DockerRunOptions.WordsAfterVerb(QdValueHelpers.SplitShellWords("docker --host prod run --name x img"), "run");
        Assert.Equal("prod", a.Host);
        Assert.Equal(["--name", "x", "img"], a.Words);
        var b = DockerRunOptions.WordsAfterVerb(QdValueHelpers.SplitShellWords("docker --host=prod create img"), "create");
        Assert.Equal("prod", b.Host);
        Assert.Equal(["img"], b.Words);
        // a word equal to the verb inside the command is not the verb
        Assert.Equal(["--name", "run", "img", "run"], DockerRunOptions.WordsAfterVerb(QdValueHelpers.SplitShellWords("docker run --name run img run"), "run").Words);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // the engine mapping

    [Fact]
    public void Mapping_MapsEveryFieldOfTheSpecToTheCreateCall_AndSendsNothingElse()
    {
        var spec = V("""
            {"name":"full","image":"nginx","command":["a","b"],"entrypoint":[""],"workdir":"/w","user":"u:g","hostname":"h","domainname":"d.io","env":["A=1"],"labels":{"k":"v"},"tty":true,"openStdin":true,
             "ports":[{"private":80,"public":8080,"ip":"127.0.0.1"},{"private":80,"type":"udp"},{"private":443,"public":0}],"publishAll":true,
             "mounts":[{"type":"bind","source":"/srv//x/","destination":"/b","readOnly":true},{"type":"volume","source":"v","destination":"/v"},{"type":"volume","destination":"/anon"},{"type":"tmpfs","destination":"/t","tmpfsSizeBytes":1024}],
             "networks":[{"name":"n1","aliases":["a1"],"ipv4Address":"10.0.0.5"},{"name":"n2"}],"dns":["1.1.1.1"],"dnsSearch":["s"],"dnsOptions":["o"],"extraHosts":["h:1.2.3.4"],
             "restartPolicy":"on-failure","maxRetries":3,"memoryBytes":10485760,"memoryReservationBytes":5242880,"memorySwapBytes":-1,"cpus":1.5,"cpuShares":100,"cpusetCpus":"0","pidsLimit":10,"shmSizeBytes":2048,
             "ulimits":[{"name":"nofile","soft":1,"hard":2}],"healthcheck":{"test":["CMD-SHELL","x"],"intervalSeconds":1.5,"timeoutSeconds":2,"startPeriodSeconds":3,"retries":4},"stopSignal":"SIGINT","stopTimeoutSeconds":9,
             "init":true,"readOnlyRootfs":true,"autoRemove":true,"logDriver":"syslog","logOptions":{"a":"b"},"sysctls":{"s":"1"},"capAdd":["NET_ADMIN"],"capDrop":["ALL"],"privileged":true,
             "devices":[{"host":"/dev/a"},{"host":"/dev/b","container":"/dev/c","permissions":"r"}],"securityOpt":["x"],"pidMode":"host","ipcMode":"host","usernsMode":"host","cgroupnsMode":"host","platform":"linux/arm64"}
            """);
        var m = DockerContainers.MapSpec(spec);
        Assert.Equal("full", m.Name);
        Assert.Equal("linux/arm64", m.Platform);
        J.Eq("""
            {"Image":"nginx:latest","Cmd":["a","b"],"Entrypoint":[""],"WorkingDir":"/w","User":"u:g","Hostname":"h","Domainname":"d.io","Env":["A=1"],"Labels":{"k":"v"},"Tty":true,"OpenStdin":true,"AttachStdin":false,
             "ExposedPorts":{"80/tcp":{},"80/udp":{},"443/tcp":{}},"Healthcheck":{"Test":["CMD-SHELL","x"],"Interval":1500000000,"Timeout":2000000000,"StartPeriod":3000000000,"Retries":4},"StopSignal":"SIGINT","StopTimeout":9}
            """, m.Config);
        J.Eq("""
            {"PortBindings":{"80/tcp":[{"HostIp":"127.0.0.1","HostPort":"8080"}],"80/udp":[{"HostIp":"","HostPort":""}],"443/tcp":[{"HostIp":"","HostPort":""}]},"PublishAllPorts":true,
             "Mounts":[{"Type":"bind","Source":"/srv/x","Target":"/b","ReadOnly":true},{"Type":"volume","Source":"v","Target":"/v"},{"Type":"volume","Target":"/anon"},{"Type":"tmpfs","Target":"/t","TmpfsOptions":{"SizeBytes":1024}}],
             "NetworkMode":"n1","Dns":["1.1.1.1"],"DnsSearch":["s"],"DnsOptions":["o"],"ExtraHosts":["h:1.2.3.4"],"RestartPolicy":{"Name":"on-failure","MaximumRetryCount":3},"Memory":10485760,"MemoryReservation":5242880,"MemorySwap":-1,
             "NanoCpus":1500000000,"CpuShares":100,"CpusetCpus":"0","PidsLimit":10,"ShmSize":2048,"Ulimits":[{"Name":"nofile","Soft":1,"Hard":2}],"Init":true,"ReadonlyRootfs":true,"AutoRemove":true,
             "LogConfig":{"Type":"syslog","Config":{"a":"b"}},"Sysctls":{"s":"1"},"CapAdd":["NET_ADMIN"],"CapDrop":["ALL"],"Privileged":true,
             "Devices":[{"PathOnHost":"/dev/a","PathInContainer":"/dev/a","CgroupPermissions":"rwm"},{"PathOnHost":"/dev/b","PathInContainer":"/dev/c","CgroupPermissions":"r"}],"SecurityOpt":["x"],
             "PidMode":"host","IpcMode":"host","UsernsMode":"host","CgroupnsMode":"host"}
            """, m.HostConfig);
        J.Eq("""{"EndpointsConfig":{"n1":{"Aliases":["a1"],"IPAMConfig":{"IPv4Address":"10.0.0.5"}}}}""", m.Networking);
        var extra = Assert.Single(m.ExtraNetworks);
        Assert.Equal(("n2", null, null, null), (extra.Name, extra.Aliases, extra.Ipv4Address, extra.Ipv6Address));
    }

    [Fact]
    public void Mapping_AMinimalSpecSendsTheImageAndAttachStdinFalse_AnEmptyHostConfig()
    {
        var m = DockerContainers.MapSpec(V("""{"image":"busybox"}"""));
        J.Eq("""{"Image":"busybox:latest","AttachStdin":false}""", m.Config);
        J.Eq("{}", m.HostConfig);
        Assert.Empty(m.ExtraNetworks);
        Assert.Null(m.Networking);
        // a digest is kept, a registry port is not a tag
        Assert.Equal("reg:5000/app:latest", DockerContainers.MapSpec(V("""{"image":"reg:5000/app"}""")).Config["Image"]!.ToString());
        Assert.Equal("app@sha256:abc", DockerContainers.MapSpec(V("""{"image":"app@sha256:abc"}""")).Config["Image"]!.ToString());
    }

    [Fact]
    public void Mapping_TheFirstNetworkIsTheMode_OrTheNetworkTheModeNames_TheOthersAreConnectedAfterTheCreate()
    {
        Assert.Equal("x", DockerContainers.MapSpec(V("""{"image":"a","networks":[{"name":"x"},{"name":"y"}]}""")).HostConfig["NetworkMode"]!.ToString());
        var named = DockerContainers.MapSpec(V("""{"image":"a","networkMode":"y","networks":[{"name":"x"},{"name":"y","aliases":["q"]}]}"""));
        Assert.Equal("y", named.HostConfig["NetworkMode"]!.ToString());
        J.Eq("""{"EndpointsConfig":{"y":{"Aliases":["q"]}}}""", named.Networking);
        Assert.Equal(["x"], named.ExtraNetworks.Select(n => n.Name).ToList());
        Assert.Equal("host", DockerContainers.MapSpec(V("""{"image":"a","networkMode":"host"}""")).HostConfig["NetworkMode"]!.ToString());
    }

    // ---------------------------------------------------------------------------------------------------------------
    // canonical specs

    [Fact]
    public void Canonical_TwoWaysToWriteTheSameConfigurationCompareEqual_ARealDifferenceIsNamed()
    {
        var a = V("""{"image":"nginx","name":"x","env":["B=2","A=1"],"ports":[{"private":80,"public":0,"type":"tcp","ip":"0.0.0.0"}],"restartPolicy":"no","capAdd":["net_admin"]}""");
        var b = V("""{"image":"nginx:latest","name":"x","env":["A=1","B=2"],"ports":[{"private":80}],"capAdd":["NET_ADMIN"],"networkMode":"bridge"}""");
        Assert.True(J.Same(DockerContainers.CanonicalSpec(a), DockerContainers.CanonicalSpec(b)));
        Assert.Empty(DockerContainers.ChangedFields(a, b));
        var changed = a.Clone();
        changed.MemoryBytes = 10485760;
        changed.Workdir = "/x";
        Assert.Equal(["memoryBytes", "workdir"], DockerContainers.ChangedFields(changed, b));
    }

    [Fact]
    public void Canonical_MaskingAndResolvingAreInverseForTheSecretLikeNames()
    {
        var spec = V("""{"image":"a","env":["A=1","DB_PASSWORD=x","API_TOKEN=y"]}""");
        var shown = DockerContainers.MaskSpec(spec);
        Assert.Equal(["A=1", "DB_PASSWORD=••••••", "API_TOKEN=••••••"], shown.Env);
        J.Eq(spec.ToJson().ToJsonString(), DockerContainers.ResolveMasked(shown, ["DB_PASSWORD=x", "API_TOKEN=y"]).ToJson());
        Throws(() => DockerContainers.ResolveMasked(shown, ["DB_PASSWORD=x"]), "env API_TOKEN has no value to keep");
    }

    [Fact]
    public void Canonical_SpecFromInspectIsTheInverseOfTheMappingForAContainerTheEngineMade()
    {
        var inspect = JsonNode.Parse("""
            {"Id":"IDIDID","Name":"/x","Config":{"Image":"nginx","Hostname":"aaaaaaaaaaaa","Env":["PATH=/bin","A=1"],"Cmd":["nginx"],"Labels":{"com.docker.compose.project":"p","team":"t"}},
             "HostConfig":{"NetworkMode":"default","RestartPolicy":{"Name":"no"},"MemorySwap":0,"PidsLimit":null,"ShmSize":67108864,"LogConfig":{"Type":"json-file","Config":{}},"IpcMode":"private","CgroupnsMode":"private"},
             "Mounts":[],"NetworkSettings":{"Networks":{"bridge":{}}}}
            """.Replace("IDIDID", new string('a', 64)));
        var image = JsonNode.Parse("""{"Cmd":["nginx"],"Env":["PATH=/bin"]}""");
        J.Eq("""{"name":"x","image":"nginx","env":["A=1"],"labels":{"team":"t"}}""", DockerContainers.SpecFromInspect(inspect, image).ToJson());
    }

    // ---------------------------------------------------------------------------------------------------------------
    // contract amendments (the pure parts)

    [Fact]
    public void Amendment1_ExplicitZeroValuesEqualLeavingTheFieldOut()
    {
        var baseSpec = V("""{"image":"a","name":"x","memoryBytes":10485760,"cpus":1,"cpusetCpus":"0","tty":true,"restartPolicy":"always","env":["A=1"]}""");
        var omitted = V("""{"image":"a","name":"x"}""");
        var zeros = V("""{"image":"a","name":"x","memoryBytes":0,"cpus":0,"tty":false,"restartPolicy":"no","env":[],"dns":[],"labels":{}}""");
        Assert.True(J.Same(DockerContainers.CanonicalSpec(zeros), DockerContainers.CanonicalSpec(omitted)));
        Assert.Equal(DockerContainers.ChangedFields(omitted, baseSpec), DockerContainers.ChangedFields(zeros, baseSpec));
        Assert.Equal(["cpus", "cpusetCpus", "env", "memoryBytes", "restartPolicy", "tty"], DockerContainers.ChangedFields(omitted, baseSpec));
    }

    [Fact]
    public void Amendment4_HealthCheckDurationsMayBeFractionalSeconds_NanosecondsRoundedDown()
    {
        JsonNode? Hc(double interval, double? timeout = null, double? startPeriod = null)
        {
            var hc = new JsonObject { ["test"] = new JsonArray("CMD-SHELL", "x"), ["intervalSeconds"] = interval };
            if (timeout != null) hc["timeoutSeconds"] = timeout;
            if (startPeriod != null) hc["startPeriodSeconds"] = startPeriod;
            return DockerContainers.MapSpec(DockerContainers.Validate(new JsonObject { ["image"] = "a", ["healthcheck"] = hc })).Config["Healthcheck"];
        }
        var first = Hc(0.5, 1.25, 0.001)!;
        Assert.Equal((500_000_000d, 1_250_000_000d, 1_000_000d), (Num(first["Interval"]), Num(first["Timeout"]), Num(first["StartPeriod"])));
        Assert.Equal(290_000_000d, Num(Hc(0.29)!["Interval"]));
        Assert.Equal(1_000_000_001d, Num(Hc(1.0000000019)!["Interval"]));
        Assert.Equal(0d, Num(Hc(0.0000000009)!["Interval"]));
        Assert.Equal(30_000_000_000d, Num(Hc(30)!["Interval"]));
    }
}
