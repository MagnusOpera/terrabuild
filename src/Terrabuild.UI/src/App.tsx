import { CSSProperties, useEffect, useMemo, useRef, useState } from "react";
import {
  Box,
  Stack,
  rgba,
  useMantineColorScheme,
  useMantineTheme,
} from "@mantine/core";
import { useMediaQuery } from "@mantine/hooks";
import { notifications } from "@mantine/notifications";
import {
  Edge,
  MarkerType,
  Node,
  OnNodesChange,
  Position,
  ReactFlowInstance,
  applyNodeChanges,
  useEdgesState,
  useNodesState,
} from "reactflow";
import "reactflow/dist/style.css";
import dagre from "@dagrejs/dagre";
import { Terminal } from "@xterm/xterm";
import { FitAddon } from "@xterm/addon-fit";
import "@xterm/xterm/css/xterm.css";
import BuildControlsPanel from "./components/BuildControlsPanel";
import CacheManagementPanel from "./components/CacheManagementPanel";
import BuildDetailsPanel from "./components/BuildDetailsPanel";
import BuildLogPanel from "./components/BuildLogPanel";
import GraphPanel from "./components/GraphPanel";
import NodeDetailsPanel from "./components/NodeDetailsPanel";
import SidebarLayout from "./components/SidebarLayout";
import SidebarHeader from "./components/SidebarHeader";
import {
  GraphNode,
  GraphResponse,
  ProjectInfo,
  ProjectNode,
  ProjectStatus,
  TargetSummary,
} from "./types";

type ProjectStatusMap = Record<string, ProjectStatus["status"]>;

const nodeWidth = 320;
const nodeHeight = 120;
const nodePadding = 32;
const phasePadding = 48;
const phaseHeaderHeight = 48;
const phaseNodeGap = 32;
const startupToastId = "workspace-startup-loading";
const graphLoadToastId = "workspace-graph-loading";
const clearCacheToastId = "workspace-clear-cache-loading";

const layoutGraph = (nodes: Node[], edges: Edge[]) => {
  const graph = new dagre.graphlib.Graph();
  graph.setDefaultEdgeLabel(() => ({}));
  graph.setGraph({ rankdir: "RL", nodesep: 100, ranksep: 200, ranker: "longest-path" });

  nodes.forEach((node) => {
    const data = node.data as { layoutWidth?: number; layoutHeight?: number };
    graph.setNode(node.id, {
      width: data.layoutWidth ?? nodeWidth,
      height: data.layoutHeight ?? nodeHeight,
    });
  });
  edges.forEach((edge) => graph.setEdge(edge.source, edge.target));

  dagre.layout(graph);

  const layoutedNodes = nodes.map((node) => {
    const position = graph.node(node.id);
    const data = node.data as { layoutWidth?: number; layoutHeight?: number };
    const width = data.layoutWidth ?? nodeWidth;
    const height = data.layoutHeight ?? nodeHeight;
    return {
      ...node,
      position: {
        x: position.x - width / 2,
        y: position.y - height / 2,
      },
    };
  });

  return { nodes: layoutedNodes, edges };
};

const App = () => {
  const [targets, setTargets] = useState<string[]>([]);
  const [projects, setProjects] = useState<ProjectInfo[]>([]);
  const [workspaceLoading, setWorkspaceLoading] = useState(true);
  const [graphLoading, setGraphLoading] = useState(false);
  const [graphReloadVersion, setGraphReloadVersion] = useState(0);
  const [selectedTargets, setSelectedTargets] = useState<string[]>([]);
  const [selectedProjects, setSelectedProjects] = useState<string[]>([]);
  const [clearCacheChecked, setClearCacheChecked] = useState(false);
  const [clearHomeChecked, setClearHomeChecked] = useState(false);
  const [clearCacheRunning, setClearCacheRunning] = useState(false);
  const [graph, setGraph] = useState<GraphResponse | null>(null);
  const [graphError, setGraphError] = useState<string | null>(null);
  const [buildError, setBuildError] = useState<string | null>(null);
  const [buildRunning, setBuildRunning] = useState(false);
  const [forceBuild, setForceBuild] = useState(false);
  const [retryBuild, setRetryBuild] = useState(true);
  const [logBuild, setLogBuild] = useState(false);
  const [debugBuild, setDebugBuild] = useState(false);
  const [showIgnored, setShowIgnored] = useState(false);
  const [showHashes, setShowHashes] = useState(false);
  const [showPhases, setShowPhases] = useState(false);
  const [parallelism, setParallelism] = useState("");
  const [engine, setEngine] = useState("default");
  const [configuration, setConfiguration] = useState("");
  const [environment, setEnvironment] = useState("");
  const [selectedProject, setSelectedProject] = useState<ProjectNode | null>(
    null
  );
  const [selectedNodeId, setSelectedNodeId] = useState<string | null>(null);
  const [selectedTargetKey, setSelectedTargetKey] = useState<string | null>(
    null
  );
  const [projectStatus, setProjectStatus] = useState<ProjectStatusMap>({});
  const [showTerminal, setShowTerminal] = useState(false);
  const [nodeResults, setNodeResults] = useState<Record<string, TargetSummary>>(
    {}
  );
  const [layoutVersion, setLayoutVersion] = useState(0);
  const [manualPositions, setManualPositions] = useState<
    Record<string, { x: number; y: number }>
  >({});
  const [draggedNodeId, setDraggedNodeId] = useState<string | null>(null);
  const [buildEndedAt, setBuildEndedAt] = useState<Date | null>(null);
  const [nodes, setNodes] = useNodesState([]);
  const [edges, setEdges, onEdgesChange] = useEdgesState([]);
  const flowInstance = useRef<ReactFlowInstance | null>(null);
  const { colorScheme } = useMantineColorScheme();
  const theme = useMantineTheme();
  const prefersDark = useMediaQuery("(prefers-color-scheme: dark)");
  const effectiveColorScheme =
    colorScheme === "auto" ? (prefersDark ? "dark" : "light") : colorScheme;

  const terminalRef = useRef<HTMLDivElement | null>(null);
  const terminal = useRef<Terminal | null>(null);
  const fitAddon = useRef<FitAddon | null>(null);
  const logAbort = useRef<AbortController | null>(null);
  const terminalReady = useRef(false);
  const activeProjectRef = useRef<string | null>(null);
  const selectedTargetKeyRef = useRef<string | null>(null);
  const resizeObserverRef = useRef<ResizeObserver | null>(null);
  const handleResizeRef = useRef<(() => void) | null>(null);
  const pendingTargetRef = useRef<{ key: string; target: GraphNode } | null>(
    null
  );
  const pendingBuildLogRef = useRef(false);
  const lastApiNoticeRef = useRef(0);
  const graphRequestSeqRef = useRef(0);
  const applyTerminalTheme = () => {
    if (!terminal.current || !terminalReady.current) {
      return;
    }
    if (!terminalRef.current || terminalRef.current.offsetWidth === 0) {
      return;
    }
    const darkBackground = theme.colors.dark[7];
    const lightBackground = theme.white;
    terminal.current.options.theme = {
      background:
        effectiveColorScheme === "dark" ? darkBackground : lightBackground,
      foreground: effectiveColorScheme === "dark" ? "#d8dbe0" : "#1f2328",
      selectionBackground:
        effectiveColorScheme === "dark" ? "#3b3f45" : "#c9d0d8",
    };
  };

  const notifyApiUnavailable = () => {
    const now = Date.now();
    if (now - lastApiNoticeRef.current < 15000) {
      return;
    }
    lastApiNoticeRef.current = now;
    notifications.show({
      color: "red",
      title: "API unavailable",
      message: "Unable to reach the Terrabuild API.",
    });
  };
  const flushPendingTerminalActions = () => {
    if (!terminalReady.current) {
      return;
    }
    if (pendingTargetRef.current) {
      const pending = pendingTargetRef.current;
      pendingTargetRef.current = null;
      void loadTargetLog(pending.key, pending.target);
    }
    if (pendingBuildLogRef.current) {
      pendingBuildLogRef.current = false;
      void startLogStreamInternal();
    }
  };

  useEffect(() => {
    if (!showTerminal) {
      return;
    }
    if (!terminalRef.current || terminal.current) {
      return;
    }
    const term = new Terminal({
      convertEol: true,
      scrollback: 3000,
      fontSize: 12,
    });
    const fit = new FitAddon();
    term.loadAddon(fit);
    terminal.current = term;
    fitAddon.current = fit;
    term.open(terminalRef.current);
    term.write("\u001b[?25l");
    terminalReady.current = true;
    applyTerminalTheme();
    flushPendingTerminalActions();
    const handleResize = () => {
      if (
        !terminalRef.current ||
        terminalRef.current.offsetWidth === 0 ||
        terminalRef.current.offsetHeight === 0
      ) {
        return;
      }
      fit.fit();
    };
    const resizeObserver = new ResizeObserver(() => {
      if (!terminalRef.current) {
        return;
      }
      if (
        terminalRef.current.offsetWidth === 0 ||
        terminalRef.current.offsetHeight === 0
      ) {
        return;
      }
      fit.fit();
    });
    resizeObserver.observe(terminalRef.current);
    resizeObserverRef.current = resizeObserver;
    handleResizeRef.current = handleResize;
    requestAnimationFrame(() => {
      if (!terminalRef.current) {
        return;
      }
      if (
        terminalRef.current.offsetWidth === 0 ||
        terminalRef.current.offsetHeight === 0
      ) {
        return;
      }
      fit.fit();
      applyTerminalTheme();
    });
    window.addEventListener("resize", handleResize);
  }, [showTerminal]);

  useEffect(() => {
    return () => {
      if (handleResizeRef.current) {
        window.removeEventListener("resize", handleResizeRef.current);
      }
      resizeObserverRef.current?.disconnect();
      if (terminal.current) {
        terminalReady.current = false;
        terminal.current.write("\u001b[?25h");
        terminal.current.dispose();
      }
      terminal.current = null;
      fitAddon.current = null;
    };
  }, []);

  useEffect(() => {
    applyTerminalTheme();
  }, [effectiveColorScheme, theme]);

  const getNodeStyle = (
    nodeId: string,
    isNamedProject: boolean,
    projectId: string = nodeId
  ): CSSProperties => {
    const isDark = effectiveColorScheme === "dark";
    const defaultBorder = isDark ? theme.colors.dark[3] : theme.colors.gray[6];
    const selectedBorder = theme.colors.blue[6];
    const nodeBackground = isDark ? theme.colors.dark[6] : theme.white;
    const nodeText = isDark ? theme.colors.gray[1] : theme.black;
    const status = projectStatus[projectId];
    const statusColor =
      status === "failed"
        ? rgba(theme.colors.red[6], isDark ? 0.35 : 0.15)
        : status === "success"
        ? rgba(theme.colors.green[6], isDark ? 0.35 : 0.15)
        : null;
    return {
      borderRadius: isNamedProject ? 9999 : 12,
      borderStyle: "solid",
      borderWidth: nodeId === selectedNodeId ? 2 : 1,
      borderColor: nodeId === selectedNodeId ? selectedBorder : defaultBorder,
      background: statusColor ?? nodeBackground,
      color: nodeText,
      padding: nodePadding,
      fontSize: 32,
      display: "flex",
      alignItems: "center",
      justifyContent: "center",
      textAlign: "center",
      width: "fit-content",
      minHeight: 80,
      whiteSpace: "nowrap",
      boxShadow:
        nodeId === selectedNodeId
          ? "0 0 0 2px rgba(34, 139, 230, 0.2)"
          : "none",
    };
  };

  useEffect(() => {
    const selected = nodes.find((node) => node.selected);
    setSelectedNodeId(selected ? selected.id : null);
  }, [nodes]);

  useEffect(() => {
    if (selectedNodeId === null) {
      setSelectedProject(null);
      setSelectedTargetKey(null);
    }
  }, [selectedNodeId]);

  useEffect(() => {
    setNodes((current) =>
      current.map((node) => {
        const project = (node.data as { meta?: ProjectNode })?.meta;
        if (!project) {
          return node;
        }
        return {
          ...node,
          style: getNodeStyle(node.id, Boolean(project.name), project.id),
        };
      })
    );
  }, [selectedNodeId, effectiveColorScheme, theme, projectStatus, setNodes]);

  useEffect(() => {
    let cancelled = false;
    notifications.show({
      id: startupToastId,
      color: "blue",
      title: "Collecting targets",
      message: "Collecting workspace targets...",
      loading: true,
      autoClose: false,
      withCloseButton: false,
    });
    const load = async () => {
      try {
        const [targetsRes, projectsRes] = await Promise.all([
          fetch("/api/targets"),
          fetch("/api/projects"),
        ]);
        if (!cancelled && targetsRes.ok) {
          setTargets(await targetsRes.json());
        } else if (!cancelled) {
          notifyApiUnavailable();
        }
        if (!cancelled && projectsRes.ok) {
          setProjects(await projectsRes.json());
        } else if (!cancelled) {
          notifyApiUnavailable();
        }
      } catch {
        if (!cancelled) {
          notifyApiUnavailable();
        }
      } finally {
        notifications.hide(startupToastId);
        if (!cancelled) {
          setWorkspaceLoading(false);
        }
      }
    };
    load().catch(() => null);
    return () => {
      cancelled = true;
      notifications.hide(startupToastId);
    };
  }, []);

  const appendBuildParams = (params: URLSearchParams) => {
    const configValue = configuration.trim();
    const envValue = environment.trim();
    if (configValue.length > 0) {
      params.set("configuration", configValue);
    }
    if (envValue.length > 0) {
      params.set("environment", envValue);
    }
    if (engine !== "default") {
      params.set("engine", engine);
    }
  };

  useEffect(() => {
    const requestSeq = graphRequestSeqRef.current + 1;
    graphRequestSeqRef.current = requestSeq;
    const abortController = new AbortController();

    const fetchGraph = async () => {
      if (selectedTargets.length === 0) {
        notifications.hide(graphLoadToastId);
        setGraphLoading(false);
        setGraph(null);
        setGraphError("Select at least one target to load the graph.");
        return;
      }

      setGraphLoading(true);
      notifications.show({
        id: graphLoadToastId,
        color: "blue",
        title: "Loading graph",
        message: "Fetching graph and build status...",
        loading: true,
        autoClose: false,
        withCloseButton: false,
      });
      setGraphError(null);
      const params = new URLSearchParams();
      selectedTargets.forEach((target) => params.append("targets", target));
      selectedProjects.forEach((project) => params.append("projects", project));
      appendBuildParams(params);
      const response = await fetch(`/api/graph?${params.toString()}`, {
        signal: abortController.signal,
      });
      if (requestSeq !== graphRequestSeqRef.current) {
        return;
      }
      if (!response.ok) {
        setGraphError(await response.text());
        setGraph(null);
        return;
      }
      const data = (await response.json()) as GraphResponse;
      setManualPositions({});
      setGraph(data);

      const statusResponse = await fetch(`/api/build/status?${params.toString()}`, {
        signal: abortController.signal,
      });
      if (requestSeq !== graphRequestSeqRef.current) {
        return;
      }
      if (statusResponse.ok) {
        const statusData = (await statusResponse.json()) as ProjectStatus[];
        const statusMap: ProjectStatusMap = {};
        statusData.forEach((item) => {
          statusMap[item.projectId] = item.status;
        });
        setProjectStatus(statusMap);
      } else {
        setProjectStatus({});
      }
    };
    fetchGraph()
      .catch((error: unknown) => {
        if (abortController.signal.aborted) {
          return;
        }
        if (error instanceof DOMException && error.name === "AbortError") {
          return;
        }
        if (requestSeq !== graphRequestSeqRef.current) {
          return;
        }
        setGraphError("Failed to load graph.");
        setGraph(null);
        notifyApiUnavailable();
      })
      .finally(() => {
        if (requestSeq !== graphRequestSeqRef.current) {
          return;
        }
        setGraphLoading(false);
        notifications.hide(graphLoadToastId);
      });
    return () => {
      abortController.abort();
    };
  }, [
    selectedTargets,
    selectedProjects,
    configuration,
    environment,
    engine,
    graphReloadVersion,
  ]);

  const baseGraph = useMemo(() => {
    if (!graph) {
      return { nodes: [], edges: [] };
    }

    const phaseId = (phase: string) => `phase:${encodeURIComponent(phase)}`;
    const projectFlowId = (projectId: string, phase?: string | null) =>
      `project:${encodeURIComponent(projectId)}:phase:${encodeURIComponent(
        phase ?? ""
      )}`;
    const phaseDependencies = graph.phases ?? {};
    const visibleGraphNodes: GraphNode[] = Object.values(graph.nodes)
      .filter((node) => showIgnored || node.action !== "ignore")
      .map((node) => ({ ...node, hashInputs: graph.hashEdges?.[node.id] }));
    if (showHashes) {
      for (const node of Object.values(graph.hashNodes ?? {})) {
        visibleGraphNodes.push({
          ...node,
          hashOnly: true,
          hashInputs: graph.hashEdges?.[node.id],
        });
      }
    }
    const participatingPhases = new Set<string>();
    const addPhase = (phase: string) => {
      if (participatingPhases.has(phase)) {
        return;
      }
      participatingPhases.add(phase);
      (phaseDependencies[phase] ?? []).forEach(addPhase);
    };
    visibleGraphNodes.forEach((node) => {
      if (showPhases && node.phase) {
        addPhase(node.phase);
      }
    });

    const projectMap = new Map<string, ProjectNode>();
    const nodeMap = new Map<string, GraphNode>();
    const graphNodeToFlowId = new Map<string, string>();
    visibleGraphNodes.forEach((node) => {
      nodeMap.set(node.id, node);
      const flowId = showPhases
        ? projectFlowId(node.projectId, node.phase)
        : node.projectId;
      graphNodeToFlowId.set(node.id, flowId);
      const existing = projectMap.get(flowId);
      if (existing) {
        existing.targets.push(node);
      } else {
        projectMap.set(flowId, {
          id: node.projectId,
          flowId,
          name: node.projectName,
          directory: node.projectDir,
          hash: node.projectHash,
          phase: showPhases ? node.phase : undefined,
          targets: [node],
        });
      }
    });

    const isDark = effectiveColorScheme === "dark";
    const edgeStroke = isDark ? theme.colors.dark[3] : theme.colors.gray[5];
    const phaseStroke = isDark ? theme.colors.blue[4] : theme.colors.blue[7];

    const projectNodes: Node[] = Array.from(projectMap.values())
      .filter((project) => project.directory !== ".")
      .map((project) => {
        const projectName = project.name?.trim();
        const hasProjectName = Boolean(projectName);
        return {
          id: project.flowId,
          data: {
            label: project.targets.every((node) => node.hashOnly)
              ? `${projectName || project.directory} · Hash only`
              : projectName || project.directory,
            meta: project,
          },
          position: { x: 0, y: 0 },
          sourcePosition: Position.Left,
          targetPosition: Position.Right,
          style: getNodeStyle(project.flowId, hasProjectName, project.id),
        };
      });

    const visibleProjects = new Set(projectNodes.map((node) => node.id));
    const edgeSet = new Set<string>();
    const projectEdges: Edge[] = [];
    nodeMap.forEach((node) => {
      const hashes = showHashes ? node.hashInputs ?? [] : [];
      [...node.dependencies, ...hashes].forEach((dependency, index) => {
        const hashEdge = index >= node.dependencies.length;
        const depNode = nodeMap.get(dependency);
        if (!depNode) {
          return;
        }
        const source = graphNodeToFlowId.get(depNode.id);
        const target = graphNodeToFlowId.get(node.id);
        if (!source || !target || source === target) {
          return;
        }
        if (!visibleProjects.has(source) || !visibleProjects.has(target)) {
          return;
        }
        const edgeId = `${source}->${target}${hashEdge ? ":hash" : ""}`;
        if (edgeSet.has(edgeId)) {
          return;
        }
        edgeSet.add(edgeId);
        projectEdges.push({
          id: edgeId,
          source,
          target,
          type: "default",
          style: hashEdge
            ? { stroke: phaseStroke, strokeDasharray: "4 5" }
            : { stroke: edgeStroke },
          markerStart: {
            type: MarkerType.ArrowClosed,
            color: edgeStroke,
            width: 52,
            height: 52,
          },
        });
      });
    });

    // A project may both plan against and deploy the same upstream build.
    // Separate parallel links so the solid execution edge cannot hide the dashed one.
    for (const edge of projectEdges) {
      if (edge.id.endsWith(":hash") && edgeSet.has(`${edge.source}->${edge.target}`)) {
        edge.style = { ...edge.style, transform: "translateY(-8px)" };
      }
    }

    const phaseProjects = new Map<string, Node[]>();
    const unphasedProjects: Node[] = [];
    projectNodes.forEach((node) => {
      const project = (node.data as { meta: ProjectNode }).meta;
      if (project.phase && participatingPhases.has(project.phase)) {
        const members = phaseProjects.get(project.phase) ?? [];
        members.push(node);
        phaseProjects.set(project.phase, members);
      } else {
        unphasedProjects.push(node);
      }
    });

    const phaseNodes: Node[] = Array.from(participatingPhases)
      .sort()
      .map((phase) => {
        const memberCount = phaseProjects.get(phase)?.length ?? 0;
        const width = nodeWidth + phasePadding * 2;
        const height =
          phaseHeaderHeight +
          phasePadding * 2 +
          Math.max(memberCount, 1) * nodeHeight +
          Math.max(memberCount - 1, 0) * phaseNodeGap;
        return {
          id: phaseId(phase),
          type: "phaseGroup",
          data: {
            kind: "phase",
            phase,
            label: phase,
            layoutWidth: width,
            layoutHeight: height,
          },
          position: { x: 0, y: 0 },
          sourcePosition: Position.Left,
          targetPosition: Position.Right,
          selectable: false,
          style: {
            width,
            height,
            borderRadius: 16,
            border: `2px dashed ${phaseStroke}`,
            background: rgba(theme.colors.blue[6], isDark ? 0.1 : 0.05),
            color: isDark ? theme.colors.blue[2] : theme.colors.blue[8],
            padding: 16,
            fontSize: 18,
            fontWeight: 600,
            textAlign: "left",
          },
        };
      });

    const unitForProject = (flowId: string) => {
      const project = projectMap.get(flowId);
      return project?.phase && participatingPhases.has(project.phase)
        ? phaseId(project.phase)
        : flowId;
    };
    const layoutEdgeSet = new Set<string>();
    const layoutEdges: Edge[] = [];
    const addLayoutEdge = (source: string, target: string) => {
      const id = `${source}->${target}`;
      if (source === target || layoutEdgeSet.has(id)) {
        return;
      }
      layoutEdgeSet.add(id);
      layoutEdges.push({ id: `layout:${id}`, source, target });
    };
    projectEdges.forEach((edge) =>
      addLayoutEdge(unitForProject(edge.source), unitForProject(edge.target))
    );

    const phaseEdges: Edge[] = [];
    Array.from(participatingPhases)
      .sort()
      .forEach((phase) => {
        (phaseDependencies[phase] ?? [])
          .filter((dependency) => participatingPhases.has(dependency))
          .sort()
          .forEach((dependency) => {
            const source = phaseId(dependency);
            const target = phaseId(phase);
            addLayoutEdge(source, target);
            phaseEdges.push({
              id: `phase:${dependency}->${phase}`,
              source,
              target,
              type: "default",
              style: { stroke: phaseStroke, strokeDasharray: "8 6" },
              markerStart: {
                type: MarkerType.ArrowClosed,
                color: phaseStroke,
                width: 40,
                height: 40,
              },
            });
          });
      });

    const layout = layoutGraph([...phaseNodes, ...unphasedProjects], layoutEdges);
    const positionedUnits = new Map(layout.nodes.map((node) => [node.id, node]));
    const positionedPhases = phaseNodes.map(
      (node) => positionedUnits.get(node.id) ?? node
    );
    const positionedUnphased = unphasedProjects.map(
      (node) => positionedUnits.get(node.id) ?? node
    );
    const positionedChildren = Array.from(phaseProjects.entries())
      .sort(([left], [right]) => left.localeCompare(right))
      .flatMap(([phase, members]) =>
        [...members]
          .sort((left, right) => left.id.localeCompare(right.id))
          .map((node, index) => ({
            ...node,
            parentNode: phaseId(phase),
            extent: "parent" as const,
            position: {
              x: phasePadding,
              y: phaseHeaderHeight + phasePadding + index * (nodeHeight + phaseNodeGap),
            },
          }))
      );

    return {
      nodes: [...positionedPhases, ...positionedUnphased, ...positionedChildren],
      edges: [...projectEdges, ...phaseEdges],
    };
  }, [graph, showIgnored, showHashes, showPhases, selectedNodeId, layoutVersion, effectiveColorScheme, theme]);

  useEffect(() => {
    const isDark = effectiveColorScheme === "dark";
    const defaultStroke = isDark ? theme.colors.dark[3] : theme.colors.gray[5];
    const highlightStroke = theme.colors.blue[6];
    setEdges((current) =>
      current.map((edge) => {
        const isConnected =
          (draggedNodeId !== null &&
            (edge.source === draggedNodeId || edge.target === draggedNodeId)) ||
          (selectedNodeId !== null &&
            (edge.source === selectedNodeId || edge.target === selectedNodeId));
        const stroke = isConnected ? highlightStroke : defaultStroke;
        return {
          ...edge,
          style: {
            ...edge.style,
            stroke,
            strokeWidth: isConnected ? 2 : 1,
          },
          markerStart:
            edge.markerStart && typeof edge.markerStart === "object"
              ? {
                  ...edge.markerStart,
                  color: stroke,
                }
              : edge.markerStart,
        };
      })
    );
  }, [draggedNodeId, selectedNodeId, effectiveColorScheme, theme, setEdges]);

  const nodeCount = graph ? Object.keys(graph.nodes).length : 0;
  const rootNodeCount = graph?.rootNodes?.length ?? 0;
  const formatLabel = (value: string) =>
    value.length > 0 ? value[0].toUpperCase() + value.slice(1) : value;
  const engineValue = engine === "default" ? graph?.engine ?? "default" : engine;
  const configValue =
    configuration.trim().length > 0
      ? configuration.trim()
      : graph?.configuration ?? "default";
  const environmentValue =
    environment.trim().length > 0
      ? environment.trim()
      : graph?.environment ?? "default";
  const engineLabel = formatLabel(engineValue);
  const configurationLabel = formatLabel(configValue);
  const environmentLabel = formatLabel(environmentValue);

  useEffect(() => {
    if (!graph) {
      setNodes([]);
      setEdges([]);
      return;
    }
    const manualKeys = Object.keys(manualPositions);
    if (manualKeys.length > 0) {
      setNodes((current) =>
        current.map((node) => ({
          ...node,
          position: manualPositions[node.id] ?? node.position,
        }))
      );
      return;
    }
    setNodes(baseGraph.nodes);
    setEdges(baseGraph.edges);
    requestAnimationFrame(() => {
      flowInstance.current?.fitView({
        padding: 0.5,
        duration: 300,
        minZoom: 0.1,
      });
    });
  }, [graph, baseGraph, manualPositions, setNodes, setEdges]);

  const startLogStreamInternal = async () => {
    if (!terminal.current) {
      return;
    }
    terminal.current.reset();
    setShowTerminal(true);
    logAbort.current?.abort();
    const controller = new AbortController();
    logAbort.current = controller;

    let response: Response;
    try {
      response = await fetch("/api/build/log", { signal: controller.signal });
    } catch {
      notifyApiUnavailable();
      setBuildRunning(false);
      return;
    }
    if (!response.body) {
      return;
    }
    const reader = response.body.getReader();
    const decoder = new TextDecoder();
    const scrollTerminalToBottom = () => {
      terminal.current?.scrollToBottom();
    };
    while (true) {
      const { value, done } = await reader.read();
      if (done) {
        break;
      }
      if (value) {
        const chunk = decoder.decode(value, { stream: true });
        terminal.current.write(chunk);
        scrollTerminalToBottom();
      }
    }
    try {
      const params = new URLSearchParams();
      selectedTargets.forEach((target) => params.append("targets", target));
      selectedProjects.forEach((project) => params.append("projects", project));
      const statusResponse = await fetch(
        `/api/build/status?${params.toString()}`
      );
      if (statusResponse.ok) {
        const statusData = (await statusResponse.json()) as ProjectStatus[];
        const hasFailure = statusData.some((item) => item.status === "failed");
        notifications.show({
          color: hasFailure ? "red" : "green",
          title: hasFailure ? "Build completed with failures" : "Build completed",
          message: hasFailure
            ? "One or more targets failed."
            : "All targets completed successfully.",
        });
      } else {
        notifications.show({
          color: "yellow",
          title: "Build completed",
          message: "Unable to fetch build status.",
        });
      }
    } catch {
      notifications.show({
        color: "yellow",
        title: "Build completed",
        message: "Unable to fetch build status.",
      });
    }
    setBuildRunning(false);
  };
  
  const startLogStream = async () => {
    if (!terminal.current) {
      pendingBuildLogRef.current = true;
      setShowTerminal(true);
      return;
    }
    await startLogStreamInternal();
  };

  const buildPayload = () => {
    const parallel =
      parallelism.trim().length > 0 ? Number(parallelism) : null;
    const configValue = configuration.trim();
    const envValue = environment.trim();
    const engineValue = engine === "default" ? undefined : engine;
    return {
      targets: selectedTargets,
      projects: selectedProjects,
      parallelism: parallel && parallel > 0 ? parallel : undefined,
      force: forceBuild,
      retry: retryBuild,
      log: logBuild ? true : undefined,
      debug: debugBuild ? true : undefined,
      configuration: configValue.length > 0 ? configValue : undefined,
      environment: envValue.length > 0 ? envValue : undefined,
      engine: engineValue,
    };
  };

  const copyTextToClipboard = async (value: string) => {
    if (navigator.clipboard && navigator.clipboard.writeText) {
      await navigator.clipboard.writeText(value);
      return;
    }
    const textarea = document.createElement("textarea");
    textarea.value = value;
    textarea.style.position = "fixed";
    textarea.style.opacity = "0";
    document.body.appendChild(textarea);
    textarea.select();
    document.execCommand("copy");
    document.body.removeChild(textarea);
  };

  const copyBuildCommand = async () => {
    if (selectedTargets.length === 0) {
      return;
    }
    try {
      const response = await fetch("/api/build/command", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(buildPayload()),
      });
      if (!response.ok) {
        notifications.show({
          color: "red",
          title: "Copy failed",
          message: "Failed to generate build command.",
        });
        return;
      }
      const command = await response.text();
      await copyTextToClipboard(command);
      notifications.show({
        color: "green",
        title: "Copied",
        message: "Build command copied to clipboard.",
      });
    } catch {
      notifyApiUnavailable();
      notifications.show({
        color: "red",
        title: "Copy failed",
        message: "Failed to copy build command.",
      });
    }
  };

  const clearCache = async () => {
    if (clearCacheRunning || buildRunning) {
      return;
    }
    if (!clearCacheChecked && !clearHomeChecked) {
      return;
    }
    setClearCacheRunning(true);
    notifications.show({
      id: clearCacheToastId,
      color: "blue",
      title: "Clearing cache",
      message: "Clearing selected cache scopes...",
      loading: true,
      autoClose: false,
      withCloseButton: false,
    });
    try {
      const response = await fetch("/api/cache/clear", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          cache: clearCacheChecked,
          home: clearHomeChecked,
        }),
      });
      if (!response.ok) {
        notifications.show({
          color: "red",
          title: "Cache clear failed",
          message: await response.text(),
        });
        return;
      }
      const clearedScopes = [
        clearCacheChecked ? "cache" : null,
        clearHomeChecked ? "home" : null,
      ].filter((value): value is string => value !== null);
      notifications.show({
        color: "green",
        title: "Cache cleared",
        message: `Cleared ${clearedScopes.join(" and ")}.`,
      });
      setClearCacheChecked(false);
      setClearHomeChecked(false);
      setNodeResults({});
      setGraphReloadVersion((value) => value + 1);
    } catch {
      notifyApiUnavailable();
      notifications.show({
        color: "red",
        title: "Cache clear failed",
        message: "Unable to clear cache.",
      });
    } finally {
      notifications.hide(clearCacheToastId);
      setClearCacheRunning(false);
    }
  };

  const startBuild = async () => {
    if (selectedTargets.length === 0 || buildRunning) {
      return;
    }
    setBuildRunning(true);
    setBuildError(null);
    const payload = buildPayload();
    let response: Response;
    try {
      response = await fetch("/api/build", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(payload),
      });
    } catch {
      setBuildRunning(false);
      setBuildEndedAt(null);
      notifyApiUnavailable();
      return;
    }
    if (!response.ok) {
      setBuildRunning(false);
      setBuildEndedAt(null);
      const message = await response.text();
      setBuildError(message);
      notifications.show({
        color: "red",
        title: "Build failed to start",
        message,
      });
      return;
    }
    setBuildEndedAt(null);
    notifications.show({
      color: "blue",
      title: "Build started",
      message: "Build is running.",
    });
    startLogStream().catch(() => {
      setBuildRunning(false);
      notifyApiUnavailable();
      notifications.show({
        color: "red",
        title: "Build failed",
        message: "Build log stream failed.",
      });
    });
  };

  useEffect(() => {
    if (buildRunning) {
      return;
    }
    if (selectedTargets.length === 0) {
      return;
    }
    const refresh = async () => {
      const params = new URLSearchParams();
      selectedTargets.forEach((target) => params.append("targets", target));
      selectedProjects.forEach((project) => params.append("projects", project));
      appendBuildParams(params);
      const response = await fetch(`/api/graph?${params.toString()}`);
      if (response.ok) {
        const data = (await response.json()) as GraphResponse;
        setManualPositions({});
        setGraph(data);
      }
      const statusResponse = await fetch(
        `/api/build/status?${params.toString()}`
      );
      if (statusResponse.ok) {
        const statusData = (await statusResponse.json()) as ProjectStatus[];
        const statusMap: ProjectStatusMap = {};
        statusData.forEach((item) => {
          statusMap[item.projectId] = item.status;
        });
        setProjectStatus(statusMap);
      }
    };
    refresh().catch(() => {
      notifyApiUnavailable();
    });
  }, [
    buildRunning,
    selectedTargets,
    selectedProjects,
    configuration,
    environment,
    engine,
  ]);

  const loadProjectResults = async (project: ProjectNode) => {
    const previousTargetKey = selectedTargetKeyRef.current;
    activeProjectRef.current = project.id;
    setSelectedProject(project);
    setSelectedNodeId(project.flowId);
    const freshResults: Record<string, TargetSummary> = {};
    await Promise.all(
      project.targets.map(async (node) => {
        if (node.hashOnly) return;
        const cacheKey = `${node.projectHash}/${node.target}/${node.targetHash}`;
        if (nodeResults[cacheKey]) {
          return;
        }
        const response = await fetch(
          `/api/build/result/${node.projectHash}/${node.target}/${node.targetHash}`
        );
        if (!response.ok) {
          return;
        }
        const summary = (await response.json()) as TargetSummary;
        freshResults[cacheKey] = summary;
      })
    );
    if (Object.keys(freshResults).length > 0) {
      setNodeResults((prev) => ({ ...prev, ...freshResults }));
    }
    if (activeProjectRef.current !== project.id) {
      return;
    }
    if (project.targets.length === 0) {
      return;
    }
    const selectedTargetName = previousTargetKey?.split("/", 3)[1];
    const matchingTarget = selectedTargetName
      ? project.targets.find((target) => target.target === selectedTargetName)
      : undefined;
    const resultsLookup = { ...nodeResults, ...freshResults };
    const fallbackTarget = project.targets.reduce((newest, candidate) => {
      if (!newest) {
        return candidate;
      }
      const newestKey =
        `${newest.projectHash}/${newest.target}/${newest.targetHash}`;
      const candidateKey =
        `${candidate.projectHash}/${candidate.target}/${candidate.targetHash}`;
      const newestSummary = resultsLookup[newestKey];
      const candidateSummary = resultsLookup[candidateKey];
      const newestTime = newestSummary?.endedAt
        ? Date.parse(newestSummary.endedAt)
        : Number.NEGATIVE_INFINITY;
      const candidateTime = candidateSummary?.endedAt
        ? Date.parse(candidateSummary.endedAt)
        : Number.NEGATIVE_INFINITY;
      if (candidateTime === newestTime) {
        return candidate.target.localeCompare(newest.target) > 0
          ? candidate
          : newest;
      }
      return candidateTime > newestTime ? candidate : newest;
    }, null as GraphNode | null);
    const nextTarget = matchingTarget ?? fallbackTarget;
    if (!nextTarget) {
      return;
    }
    const nextKey =
      `${nextTarget.projectHash}/${nextTarget.target}/${nextTarget.targetHash}`;
    if (nextTarget.hashOnly) {
      setSelectedTargetKey(nextKey);
      setShowTerminal(false);
      return;
    }
    if (showTerminal) {
      await showTargetLog(nextKey, nextTarget, true);
      return;
    }
    if (terminal.current) {
      await loadTargetLog(nextKey, nextTarget, false);
      return;
    }
    await showTargetLog(nextKey, nextTarget, true);
  };

  const loadTargetLog = async (
    key: string,
    target: GraphNode,
    ensureExpanded: boolean = true
  ) => {
    if (!terminal.current) {
      return;
    }
    const summary = nodeResults[key];
    if (summary?.endedAt) {
      setBuildEndedAt(new Date(summary.endedAt));
    } else {
      setBuildEndedAt(null);
    }
    setSelectedTargetKey(key);
    selectedTargetKeyRef.current = key;
    terminal.current.reset();
    if (ensureExpanded) {
      setShowTerminal(true);
    }
    try {
      const response = await fetch(
        `/api/build/target-log/${target.projectHash}/${target.target}/${target.targetHash}`
      );
      if (!response.ok) {
        if (selectedTargetKeyRef.current !== key) {
          return;
        }
        terminal.current.write("No cached log available.\n");
        terminal.current.scrollToBottom();
        return;
      }
      const log = await response.text();
      if (selectedTargetKeyRef.current !== key) {
        return;
      }
      terminal.current.write(log.length > 0 ? log : "No cached log available.\n");
      terminal.current.scrollToBottom();
    } catch {
      if (selectedTargetKeyRef.current !== key) {
        return;
      }
      terminal.current.write("Failed to load cached log.\n");
      terminal.current.scrollToBottom();
    }
  };

  const showTargetLog = async (
    key: string,
    target: GraphNode,
    forceShow: boolean = false
  ) => {
    if (target.hashOnly) {
      setSelectedTargetKey(key);
      setShowTerminal(false);
      return;
    }
    if (!forceShow && selectedTargetKey === key) {
      setSelectedTargetKey(null);
      selectedTargetKeyRef.current = null;
      setShowTerminal(false);
      setBuildEndedAt(null);
      return;
    }
    if (!terminal.current) {
      pendingTargetRef.current = { key, target };
      setShowTerminal(true);
      return;
    }
    await loadTargetLog(key, target);
  };

  useEffect(() => {
    selectedTargetKeyRef.current = selectedTargetKey;
    if (!selectedTargetKey) {
      return;
    }
    const summary = nodeResults[selectedTargetKey];
    if (summary?.endedAt) {
      setBuildEndedAt(new Date(summary.endedAt));
    }
  }, [selectedTargetKey, nodeResults]);

  const handleNodesChange: OnNodesChange = (changes) => {
    setNodes((current) => {
      const updated = applyNodeChanges(changes, current);
      const positions: Record<string, { x: number; y: number }> = {};
      updated.forEach((node) => {
        positions[node.id] = node.position;
        if (node.selected) {
          setSelectedNodeId(node.id);
        }
      });
      setManualPositions(positions);
      return updated;
    });
  };

  const terminalBackground =
    effectiveColorScheme === "dark" ? theme.colors.dark[7] : theme.white;
  const buildLogTitle = buildEndedAt
    ? `Build Log ${buildEndedAt
        .toISOString()
        .replace("T", " ")
        .replace("Z", "")
        .slice(0, 19)}`
    : "Build Log";

  return (
    <SidebarLayout
      sidebarWidth={360}
      sidebarStyle={{
        background:
          effectiveColorScheme === "dark"
            ? "rgba(20, 20, 23, 0.92)"
            : "rgba(250, 250, 250, 0.95)",
        paddingLeft:
          "calc(var(--mantine-spacing-md) - var(--mantine-spacing-xs))",
        paddingRight:
          "calc(var(--mantine-spacing-md) - var(--mantine-spacing-xs))",
      }}
      mainStyle={{ minHeight: 0 }}
      sidebar={
        <>
          <Box
            style={{
              flexShrink: 0,
              paddingBottom: theme.spacing.xs,
              paddingLeft: theme.spacing.xs,
              paddingRight: theme.spacing.xs,
            }}
          >
            <SidebarHeader />
          </Box>

        <Box
          style={{
            flex: 1,
            overflowY: "auto",
            marginTop: theme.spacing.xs,
            paddingBottom: theme.spacing.md,
            paddingLeft: theme.spacing.xs,
            paddingRight: theme.spacing.xs,
          }}
        >
          <Stack gap="md">
            <BuildControlsPanel
              targets={targets}
              selectedTargets={selectedTargets}
              onTargetsChange={setSelectedTargets}
              controlsDisabled={workspaceLoading || graphLoading}
              forceBuild={forceBuild}
              retryBuild={retryBuild}
              onForceBuildChange={setForceBuild}
              onRetryBuildChange={setRetryBuild}
              logBuild={logBuild}
              onLogBuildChange={setLogBuild}
              debugBuild={debugBuild}
              onDebugBuildChange={setDebugBuild}
              showIgnored={showIgnored}
              onShowIgnoredChange={(checked) => {
                setManualPositions({});
                setShowIgnored(checked);
              }}
              showHashes={showHashes}
              onShowHashesChange={(checked) => {
                setManualPositions({});
                setShowHashes(checked);
                setSelectedProject(null);
                setSelectedNodeId(null);
              }}
              showPhases={showPhases}
              onShowPhasesChange={(checked) => {
                setManualPositions({});
                setShowPhases(checked);
              }}
              projects={projects}
              selectedProjects={selectedProjects}
              onProjectsChange={setSelectedProjects}
              configuration={configuration}
              onConfigurationChange={setConfiguration}
              environment={environment}
              onEnvironmentChange={setEnvironment}
              engine={engine}
              onEngineChange={setEngine}
              parallelism={parallelism}
              onParallelismChange={setParallelism}
              buildRunning={buildRunning}
              buildError={buildError}
              onStartBuild={startBuild}
              onCopyBuildCommand={copyBuildCommand}
            />

            <CacheManagementPanel
              clearCache={clearCacheChecked}
              clearHome={clearHomeChecked}
              onClearCacheChange={setClearCacheChecked}
              onClearHomeChange={setClearHomeChecked}
              onClearCache={clearCache}
              clearCacheDisabled={
                clearCacheRunning ||
                buildRunning ||
                workspaceLoading ||
                graphLoading ||
                (!clearCacheChecked && !clearHomeChecked)
              }
              clearCacheRunning={clearCacheRunning}
              disabled={workspaceLoading || graphLoading}
            />

            <BuildDetailsPanel
              graph={graph}
              nodeCount={nodeCount}
              rootNodeCount={rootNodeCount}
              configurationLabel={configurationLabel}
              environmentLabel={environmentLabel}
              engineLabel={engineLabel}
            />

            <NodeDetailsPanel
              selectedProject={selectedProject}
              selectedTargetKey={selectedTargetKey}
              nodeResults={nodeResults}
              explanations={graph?.explanations ?? {}}
              onSelectTarget={showTargetLog}
            />
          </Stack>
        </Box>
        </>
      }
    >
      <Box
        style={{
          height: "100%",
          minHeight: 0,
          display: "flex",
          flexDirection: "column",
          gap: theme.spacing.md,
        }}
      >
        <Box style={{ flex: 1, minHeight: 0 }}>
          <GraphPanel
            graph={graph}
            graphError={graphError}
            nodes={nodes}
            edges={edges}
            onInit={(instance) => {
              flowInstance.current = instance;
            }}
            onNodesChange={handleNodesChange}
            onEdgesChange={onEdgesChange}
            onNodeClick={(_, node) => {
              const project = node.data.meta as ProjectNode | undefined;
              if (project) {
                loadProjectResults(project);
              }
            }}
            onNodeDragStart={(_, node) => {
              const project = node.data.meta as ProjectNode | undefined;
              if (project) {
                setDraggedNodeId(node.id);
                loadProjectResults(project);
              }
            }}
            onNodeDragStop={() => setDraggedNodeId(null)}
            onReflow={() => {
              setManualPositions({});
              setLayoutVersion((value) => value + 1);
            }}
          />
        </Box>

        <BuildLogPanel
          showTerminal={showTerminal}
          buildRunning={buildRunning}
          title={buildLogTitle}
          onToggle={() => setShowTerminal((value) => !value)}
          terminalRef={terminalRef}
          background={terminalBackground}
        />
      </Box>
    </SidebarLayout>
  );
};

export default App;
