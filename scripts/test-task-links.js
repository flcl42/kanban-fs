const assert = require("assert/strict");
const { buildFolderConfigMap, parseBoardConfig } = require("../out/board-config.js");
const { parseTaskMarkdown } = require("../out/task-metadata.js");
const {
  findTaskLinkActions,
  getTaskPropertyAction,
  getTaskPropertyActions,
} = require("../out/task-links.js");

const task = `# Example task

Agent: 019d00bc-adea-7442-8438-25433de1aa9b
Project: C:\\work\\demo
URL: https://example.com/task
Relative: docs\\readme.md

Body starts here.
`;

const actions = findTaskLinkActions(task);

assert.equal(actions.length, 6, "expected six task link actions");
assert.deepEqual(
  actions.map((action) => ({
    line: action.line,
    title: action.title,
    command: action.command,
    value: action.value,
  })),
  [
    {
      line: 2,
      title: "Connect",
      command: "resumeAgent",
      value: "019d00bc-adea-7442-8438-25433de1aa9b",
    },
    {
      line: 2,
      title: "Shell",
      command: "openAgentShell",
      value: "019d00bc-adea-7442-8438-25433de1aa9b",
    },
    {
      line: 3,
      title: "Terminal",
      command: "openPath",
      value: "C:\\work\\demo",
    },
    {
      line: 3,
      title: "Code",
      command: "openCode",
      value: "C:\\work\\demo",
    },
    {
      line: 3,
      title: "Shell",
      command: "openExternalShell",
      value: "C:\\work\\demo",
    },
    {
      line: 4,
      title: "Open",
      command: "openUrl",
      value: "https://example.com/task",
    },
  ]
);

const deepseekActions = findTaskLinkActions(`# DeepCode review

Tags: ds, review
Agent: ace7e642-05b3-4e2b-af77-3b95bd453032
Repo: D:\\base\\projects\\nmc\\review-deepskeek

## Description
`);
const deepseekConnect = deepseekActions.find(
  (action) => action.command === "resumeAgent"
);
assert.ok(deepseekConnect, "DeepCode task should expose a Connect action");
assert.equal(deepseekConnect.agentKind, "deepseek");
assert.equal(deepseekConnect.repoPath, "D:\\base\\projects\\nmc\\review-deepskeek");
assert.equal(deepseekConnect.ticketTitle, "DeepCode review");

const noActions = findTaskLinkActions(`# Title

Intro: this is body text without a separating blank line
still body text
`);

assert.equal(noActions.length, 0, "body text should not be treated as task metadata");
assert.deepEqual(getTaskPropertyAction("Repo", "C:\\work\\demo"), {
  command: "openPath",
  title: "Terminal",
  value: "C:\\work\\demo",
});
assert.deepEqual(getTaskPropertyActions("Repo", "C:\\work\\demo"), [
  {
    command: "openPath",
    title: "Terminal",
    value: "C:\\work\\demo",
  },
  {
    command: "openCode",
    title: "Code",
    value: "C:\\work\\demo",
  },
  {
    command: "openExternalShell",
    title: "Shell",
    value: "C:\\work\\demo",
  },
]);
assert.deepEqual(getTaskPropertyAction("Link", "https://example.com/task"), {
  command: "openUrl",
  title: "Open",
  value: "https://example.com/task",
});
assert.deepEqual(getTaskPropertyAction("Agent", "session_1d11f261-5711-42ff-8a3a-fb7146ec5988"), {
  command: "resumeAgent",
  title: "Connect",
  value: "session_1d11f261-5711-42ff-8a3a-fb7146ec5988",
});
assert.deepEqual(getTaskPropertyAction("Agent", "ses_fd76fc5e6ffeQJ9GZMIaR6Hq5e"), {
  command: "resumeAgent",
  title: "Connect",
  value: "ses_fd76fc5e6ffeQJ9GZMIaR6Hq5e",
});
assert.deepEqual(getTaskPropertyAction("Agent", "devin:abc12345"), {
  command: "resumeAgent",
  title: "Connect",
  value: "devin:abc12345",
});
assert.equal(
  getTaskPropertyAction("Agent", "clumsy-sesame"),
  null,
  "bare Devin session names should require a Devin task hint"
);
assert.deepEqual(getTaskPropertyActions("Agent", "clumsy-sesame", { agentKind: "devin" }), [
  {
    command: "resumeAgent",
    title: "Connect",
    value: "clumsy-sesame",
  },
  {
    command: "openAgentShell",
    title: "Shell",
    value: "clumsy-sesame",
  },
]);
assert.deepEqual(getTaskPropertyAction("Project", "D:\\"), {
  command: "openPath",
  title: "Terminal",
  value: "D:\\",
});
assert.equal(
  getTaskPropertyAction("Project Path", "C:\\work\\demo"),
  null,
  "only Repo/Path/Project properties should create open-path actions"
);

const parsed = parseTaskMarkdown(
  `# Example task

This summary paragraph line stays: in the body because it has too many words.
Owner: Jane Doe
Project Path: C:\\work\\demo

## Notes

Body starts here.
`,
  "fallback.md"
);

assert.equal(parsed.title, "Example task");
assert.deepEqual(parsed.properties, [
  { key: "Owner", label: "Owner", value: "Jane Doe" },
  { key: "Project Path", label: "Project Path", value: "C:\\work\\demo" },
]);
assert.match(parsed.body, /This summary paragraph line stays:/);
assert.match(parsed.body, /## Notes/);
assert.doesNotMatch(parsed.body, /^Owner:/m);

const sectionActions = findTaskLinkActions(`# Example task

Agent: 019d0095-6102-7fe2-9fc8-5db0155692e9
Repo: C:\\work\\demo
This body line has five words: so it stays body text

## Links

Agent: 019d0095-6102-7fe2-9fc8-5db0155692ea
`);

assert.deepEqual(
  sectionActions.map((action) => ({
    line: action.line,
    command: action.command,
    value: action.value,
  })),
  [
    {
      line: 2,
      command: "resumeAgent",
      value: "019d0095-6102-7fe2-9fc8-5db0155692e9",
    },
    {
      line: 2,
      command: "openAgentShell",
      value: "019d0095-6102-7fe2-9fc8-5db0155692e9",
    },
    {
      line: 3,
      command: "openPath",
      value: "C:\\work\\demo",
    },
    {
      line: 3,
      command: "openCode",
      value: "C:\\work\\demo",
    },
    {
      line: 3,
      command: "openExternalShell",
      value: "C:\\work\\demo",
    },
  ]
);

const boardConfig = parseBoardConfig(`folders:
  Backlog:
    title: Backlog
    priorities:
      old.md: 2
      keep.md: 1
  Doing: In Progress
`);

assert.equal(
  boardConfig.folderMap.get("Backlog")?.cardPriorities.get("keep.md"),
  1
);
assert.equal(
  boardConfig.folderMap.get("Backlog")?.cardPriorities.get("old.md"),
  2
);

const updatedFolders = buildFolderConfigMap(
  [
    { id: "Backlog", name: "Backlog" },
    { id: "Doing", name: "In Progress" },
  ],
  boardConfig,
  new Map([
    [
      "Backlog",
      ["moved.md", "keep.md"],
    ],
    ["Doing", []],
  ])
);

assert.deepEqual(updatedFolders, {
  Backlog: {
    priorities: ["moved.md", "keep.md"],
  },
  Doing: "In Progress",
});

const secondaryHeadingTitle = parseTaskMarkdown(
  `## [bug] Ship it

Owner: Jane
`,
  "fallback.md"
);

assert.equal(
  secondaryHeadingTitle.title,
  "[bug] Ship it",
  "the first markdown heading should be usable as the card title even when it is not an H1"
);

const cursorDisplay = parseTaskMarkdown(
  `# Example task

Project: {{CURSOR}}
Owner: Jane
`,
  "fallback.md"
);

const opencodeActions = findTaskLinkActions(`# opencode task

Tags: oc
Agent: ses_fd76fc5e6ffeQJ9GZMIaR6Hq5e
Repo: D:\\base\\projects\\demo
`);
const opencodeConnect = opencodeActions.find(
  (action) => action.command === "resumeAgent"
);
assert.ok(opencodeConnect, "opencode task should expose a Connect action");
assert.equal(opencodeConnect.agentKind, "opencode");
const opencodeShell = opencodeActions.find(
  (action) => action.command === "openAgentShell"
);
assert.ok(opencodeShell, "opencode task should expose a Shell action for external terminals");
assert.equal(opencodeShell.title, "Shell");
assert.equal(opencodeShell.value, "ses_fd76fc5e6ffeQJ9GZMIaR6Hq5e");
assert.equal(opencodeShell.agentKind, "opencode");
assert.equal(opencodeShell.repoPath, "D:\\base\\projects\\demo");
assert.equal(opencodeShell.ticketTitle, "opencode task");

const repoShellActions = getTaskPropertyActions("Repo", "D:\\base\\projects\\demo");
const repoShell = repoShellActions.find(
  (action) => action.command === "openExternalShell"
);
assert.ok(repoShell, "Repo property should expose a Shell action for external terminals");
assert.equal(repoShell.title, "Shell");
assert.equal(repoShell.value, "D:\\base\\projects\\demo");

const devinActions = findTaskLinkActions(`# Devin task

Tags: agent=devin
Agent: clumsy-sesame
Repo: D:\\base\\projects\\demo
`);
const devinConnect = devinActions.find(
  (action) => action.command === "resumeAgent"
);
assert.ok(devinConnect, "Devin task should expose a Connect action");
assert.equal(devinConnect.agentKind, "devin");
assert.equal(devinConnect.value, "clumsy-sesame");

const devinModelActions = findTaskLinkActions(`# Devin model task

Model: devin/adaptive
Agent: artistic-source
Repo: D:\\base\\projects\\demo
`);
const devinModelConnect = devinModelActions.find(
  (action) => action.command === "resumeAgent"
);
assert.ok(devinModelConnect, "Devin Model task should expose a Connect action for bare session names");
assert.equal(devinModelConnect.agentKind, "devin");
assert.equal(devinModelConnect.value, "artistic-source");

assert.deepEqual(
  cursorDisplay.properties,
  [
    { key: "Project", label: "Project", value: "" },
    { key: "Owner", label: "Owner", value: "Jane" },
  ],
  "cursor placeholders should be hidden from board property displays"
);
