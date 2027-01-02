
workspace {
    id = "6a842b8575d8c63f4ae71c4e"
    configuration = "local"
    environment = "dev"
}

phase toolchains { }

phase application {
    depends_on = [ phase.toolchains ]
}


locals {
    is_local_build = terrabuild.configuration == "local"

    dotnet = { config: local.is_local_build ? "Debug" : "Release"
               evaluate: local.is_local_build }

    dotnet_build_outputs = [ "bin/" "obj/" "**/*.binlog" ]

    runtimes = {
        dotnet: terrabuild.arch == "amd64" ? "linux-x64" : "linux-arm64"
    }

    versions = {
        dotnet_sdk: "11.0.101" # https://mcr.microsoft.com/artifact/mar/dotnet/sdk/tags
        node: "22" # https://hub.docker.com/_/node/tags
        pnpm: "10.34.9" # https://pnpm.io/installation
    }
}

target install {
    phase = phase.application
    outputs = []
    artifacts = ~workspace
    build = ~lazy
}

target build {
    phase = phase.application
    artifacts = ~managed
    depends_on = [ target.install
                   target.^build ]
}

target test {
    outputs = [ "TestResults/terrabuild.trx" ]
    phase = phase.application
    artifacts = ~managed
    depends_on = [ target.build ]
}

target dist {
    phase = phase.application
    artifacts = ~external
    depends_on = [ target.build ]
}

extension @dotnetsdk {
    script = "src/Terrabuild.Extensions/Scripts/dotnet.fss"
    image = "ghcr.io/magnusopera/terrabuild/dotnet-sdk:${project.dotnet_sdk.version}"
    platform = "linux/${terrabuild.arch}"
    defaults {
        runtime = local.runtimes.dotnet
        configuration = local.dotnet.config
        evaluate = local.dotnet.evaluate
    }
}

extension @docker {
    defaults {
        image = "ghcr.io/magnusopera/terrabuild/${replace(terrabuild.project, "_", "-")}"
    }
}

extension @pnpm {
    image = "ghcr.io/magnusopera/terrabuild/pnpm:${project.pnpm.version}"
    platform = "linux/${terrabuild.arch}"
    defaults {
        frozen = true
    }
    env {
        CI = true
    }
}
