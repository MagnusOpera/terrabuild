module Storages.Factory

// Remote artifacts go through WorkspaceArtifacts (encrypted Insights cache).
let create () : Contracts.IStorage = Local()
