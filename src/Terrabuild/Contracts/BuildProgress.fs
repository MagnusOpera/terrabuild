
namespace BuildProgress




type IBuildProgress =
    abstract BuildStarted: unit -> unit
    abstract BuildCompleted: unit -> unit

    abstract TaskScheduled: taskId:string -> label:string -> unit
    abstract BatchScheduled: (string * string) list -> unit
    abstract TaskWaitingForLock: taskId:string -> unit
    abstract TaskDownloading: taskId:string -> unit
    abstract TaskBuilding: taskId:string -> unit
    abstract PublicationQueued: unit -> unit
    abstract PublicationCompleted: unit -> unit
    abstract TaskCompleted: taskId:string -> restore:bool -> success:bool -> unit
