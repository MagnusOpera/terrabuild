import {
  Accordion,
  ActionIcon,
  Button,
  Checkbox,
  Group,
  MultiSelect,
  NumberInput,
  Paper,
  Select,
  Stack,
  Text,
  TextInput,
  useMantineColorScheme,
  useMantineTheme,
} from "@mantine/core";
import { useMediaQuery } from "@mantine/hooks";
import { IconCopy } from "@tabler/icons-react";
import { ProjectInfo } from "../types";

const engineOptions = [
  { value: "default", label: "Default" },
  { value: "docker", label: "Docker" },
  { value: "podman", label: "Podman" },
  { value: "host", label: "Host" },
];

type BuildControlsPanelProps = {
  targets: string[];
  selectedTargets: string[];
  onTargetsChange: (values: string[]) => void;
  controlsDisabled: boolean;
  forceBuild: boolean;
  retryBuild: boolean;
  onForceBuildChange: (checked: boolean) => void;
  onRetryBuildChange: (checked: boolean) => void;
  logBuild: boolean;
  onLogBuildChange: (checked: boolean) => void;
  debugBuild: boolean;
  onDebugBuildChange: (checked: boolean) => void;
  showIgnored: boolean;
  onShowIgnoredChange: (checked: boolean) => void;
  showHashes: boolean;
  onShowHashesChange: (checked: boolean) => void;
  showPhases: boolean;
  onShowPhasesChange: (checked: boolean) => void;
  projects: ProjectInfo[];
  selectedProjects: string[];
  onProjectsChange: (values: string[]) => void;
  configuration: string;
  onConfigurationChange: (value: string) => void;
  environment: string;
  onEnvironmentChange: (value: string) => void;
  engine: string;
  onEngineChange: (value: string) => void;
  parallelism: string;
  onParallelismChange: (value: string) => void;
  buildRunning: boolean;
  buildError: string | null;
  onStartBuild: () => void;
  onCopyBuildCommand: () => void;
};

const BuildControlsPanel = ({
  targets,
  selectedTargets,
  onTargetsChange,
  controlsDisabled,
  forceBuild,
  retryBuild,
  onForceBuildChange,
  onRetryBuildChange,
  logBuild,
  onLogBuildChange,
  debugBuild,
  onDebugBuildChange,
  showIgnored,
  onShowIgnoredChange,
  showHashes,
  onShowHashesChange,
  showPhases,
  onShowPhasesChange,
  projects,
  selectedProjects,
  onProjectsChange,
  configuration,
  onConfigurationChange,
  environment,
  onEnvironmentChange,
  engine,
  onEngineChange,
  parallelism,
  onParallelismChange,
  buildRunning,
  buildError,
  onStartBuild,
  onCopyBuildCommand,
}: BuildControlsPanelProps) => {
  const theme = useMantineTheme();
  const { colorScheme } = useMantineColorScheme();
  const prefersDark = useMediaQuery("(prefers-color-scheme: dark)");
  const effectiveColorScheme =
    colorScheme === "auto" ? (prefersDark ? "dark" : "light") : colorScheme;

  return (
    <Paper withBorder p="md" radius="md" shadow="md">
      <fieldset
        disabled={controlsDisabled}
        style={{ margin: 0, padding: 0, border: "none", minInlineSize: 0 }}
      >
        <Stack gap="sm">
          <MultiSelect
            data={targets.map((target) => ({ value: target, label: target }))}
            label="Targets"
            placeholder="Select targets"
            searchable
            nothingFoundMessage="No targets"
            value={selectedTargets}
            onChange={onTargetsChange}
          />

          <Group gap="md">
            <Checkbox
              label="Force"
              checked={forceBuild}
              onChange={(event) => {
                const checked = event.currentTarget.checked;
                onForceBuildChange(checked);
                if (checked) {
                  onRetryBuildChange(false);
                }
              }}
            />
            <Checkbox
              label="Retry"
              checked={retryBuild}
              onChange={(event) => {
                const checked = event.currentTarget.checked;
                onRetryBuildChange(checked);
                if (checked) {
                  onForceBuildChange(false);
                }
              }}
            />
            <Checkbox
              label="Log"
              checked={logBuild}
              onChange={(event) => {
                onLogBuildChange(event.currentTarget.checked);
              }}
            />
          </Group>

          <Accordion
            variant="contained"
            radius={0}
            defaultValue={null}
            style={{ width: "100%", marginLeft: 0, marginRight: 0 }}
            styles={{
              item: {
                borderLeft: "none",
                borderRight: "none",
                borderTop: "none",
                borderBottom: "none",
              },
              control: {
                paddingLeft: 0,
                paddingRight: 0,
                backgroundColor:
                  effectiveColorScheme === "dark"
                    ? theme.colors.dark[7]
                    : theme.white,
              },
              content: { paddingLeft: 0, paddingRight: 0 },
              panel: {
                paddingLeft: 0,
                paddingRight: 0,
                backgroundColor:
                  effectiveColorScheme === "dark"
                    ? theme.colors.dark[7]
                    : theme.white,
              },
            }}
          >
            <Accordion.Item value="advanced">
              <Accordion.Control>Advanced</Accordion.Control>
              <Accordion.Panel>
                <Stack gap="sm">
                  <MultiSelect
                    data={projects
                      .filter((project) => project.name)
                      .map((project) => ({
                        value: project.name as string,
                        label: project.name as string,
                      }))}
                    label="Projects"
                    placeholder="Select projects"
                    searchable
                    nothingFoundMessage="No projects"
                    value={selectedProjects}
                    onChange={onProjectsChange}
                  />

                  <TextInput
                    label="Configuration"
                    placeholder="default"
                    value={configuration}
                    onChange={(event) =>
                      onConfigurationChange(event.currentTarget.value)
                    }
                  />

                  <TextInput
                    label="Environment"
                    placeholder="default"
                    value={environment}
                    onChange={(event) =>
                      onEnvironmentChange(event.currentTarget.value)
                    }
                  />

                  <Select
                    data={engineOptions}
                    label="Engine"
                    value={engine}
                    onChange={(value) => onEngineChange(value ?? "default")}
                  />

                  <NumberInput
                    label="Parallelism"
                    placeholder="auto"
                    min={1}
                    value={parallelism === "" ? undefined : Number(parallelism)}
                    onChange={(value) => {
                      if (value === "" || value === null) {
                        onParallelismChange("");
                      } else {
                        onParallelismChange(String(value));
                      }
                    }}
                  />

                  <Checkbox
                    label="Show Ignored"
                    checked={showIgnored}
                    onChange={(event) =>
                      onShowIgnoredChange(event.currentTarget.checked)
                    }
                  />

                  <Checkbox
                    label="Debug"
                    checked={debugBuild}
                    onChange={(event) =>
                      onDebugBuildChange(event.currentTarget.checked)
                    }
                  />

                  <Checkbox
                    label="Show hash dependencies"
                    checked={showHashes}
                    onChange={(event) =>
                      onShowHashesChange(event.currentTarget.checked)
                    }
                  />

                  <Checkbox
                    label="Phases"
                    checked={showPhases}
                    onChange={(event) =>
                      onShowPhasesChange(event.currentTarget.checked)
                    }
                  />
                </Stack>
              </Accordion.Panel>
            </Accordion.Item>
          </Accordion>

          <Group gap="xs" wrap="nowrap">
            <Button
              onClick={onStartBuild}
              disabled={buildRunning || selectedTargets.length === 0}
              style={{ flex: 1 }}
            >
              {buildRunning ? "Building..." : "Build"}
            </Button>
            <ActionIcon
              size="lg"
              variant="light"
              onClick={onCopyBuildCommand}
              disabled={selectedTargets.length === 0}
              aria-label="Copy build command"
            >
              <IconCopy size={18} />
            </ActionIcon>
          </Group>

          {buildError && (
            <Text size="sm" c="red">
              {buildError}
            </Text>
          )}
        </Stack>
      </fieldset>
    </Paper>
  );
};

export default BuildControlsPanel;
