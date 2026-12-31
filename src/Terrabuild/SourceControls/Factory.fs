module SourceControls.Factory
open Errors
open Environment

let create (): Contracts.ISourceControl =
    let workspace = currentDir()
    if not (Git.isRepository workspace) then
        raiseInvalidArg $"Current workspace '{workspace}' is not a git repository"
    elif GitHub.Detect() then GitHub()
    else Local()
