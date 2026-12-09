const assert = require("node:assert/strict");
const {
  applyChecklistEdit,
  readChecklistItemText,
  renderMarkdownWithTaskLists,
} = require("../out/task-checklists");

const fileName = "card.md";
const render = (text) => renderMarkdownWithTaskLists(text, fileName).bodyHtml;
const edit = (text, operation) => applyChecklistEdit(text, fileName, operation);
const itemId = (text, label) => {
  const match = Array.from(render(text).matchAll(/data-task-index="(\d+)" aria-label="([^"]*)"/g))
    .find((entry) => entry[2] === label);
  assert.ok(match, "Missing to-do " + label);
  return Number(match[1]);
};
const listIds = (text) => Array.from(
  render(text).matchAll(/data-checklist-action="listEnd" data-checklist-id="(\d+)"/g),
  (match) => Number(match[1])
);

const card = [
  "# Example",
  "Agent: previous-session",
  "Project: example",
  "",
  "## Description",
  "",
  "```markdown",
  "- [ ] Example in a code block",
  "```",
  "",
  "- [ ] First",
  "  - [x] Child",
  "- [ ] Second",
  "",
  "## Review",
  "",
  "4. [ ] Review",
  "",
].join("\r\n");
const html = render(card);
assert.match(html, /<code class="language-markdown">- \[ \] Example in a code block/);
assert.equal(Array.from(html.matchAll(/class="task-list-checkbox"/g)).length, 4);
assert.equal(listIds(card).length, 3);

const first = itemId(card, "First");
const child = itemId(card, "Child");
const second = itemId(card, "Second");
const review = itemId(card, "Review");
const [childList, descriptionList, reviewList] = listIds(card);
assert.equal(
  edit(card, { type: "toggle", itemId: first, checked: true }),
  card.replace("- [ ] First", "- [x] First")
);
assert.equal(readChecklistItemText(card, fileName, child), "Child");
assert.equal(
  edit(card, { type: "editText", itemId: child, text: "Updated **child**" }),
  card.replace("  - [x] Child", "  - [x] Updated **child**")
);
assert.equal(
  edit(card, { type: "move", itemId: second, position: "before", targetId: first }),
  card.replace("- [ ] First\r\n  - [x] Child\r\n- [ ] Second", "- [ ] Second\r\n- [ ] First\r\n  - [x] Child")
);
assert.equal(
  edit(card, { type: "move", itemId: first, position: "listEnd", targetId: reviewList }),
  card.replace("- [ ] First\r\n  - [x] Child\r\n", "")
    .replace("4. [ ] Review", "4. [ ] Review\r\n4. [ ] First\r\n   - [x] Child")
);
assert.equal(
  edit(card, { type: "move", itemId: review, position: "child", targetId: first }),
  card.replace("  - [x] Child", "  - [x] Child\r\n  - [ ] Review").replace("4. [ ] Review\r\n", "")
);
assert.equal(
  edit(card, { type: "move", itemId: first, position: "after", targetId: child }),
  card,
  "a parent cannot move into its own subtree"
);
assert.equal(
  edit(card, { type: "move", itemId: first, position: "listEnd", targetId: childList }),
  card,
  "a parent cannot move into its child list"
);
assert.equal(
  edit(card, { type: "remove", itemId: first }),
  card.replace("- [ ] First\r\n  - [x] Child\r\n", "")
);
assert.equal(
  edit(card, { type: "add", position: "child", targetId: first, text: "Another child" }),
  card.replace("  - [x] Child", "  - [x] Child\r\n  - [ ] Another child")
);
assert.equal(
  edit(card, { type: "add", position: "listEnd", targetId: descriptionList, text: "Tail" }),
  card.replace("- [ ] Second", "- [ ] Second\r\n- [ ] Tail")
);

const sectionCard = "# Task\n\n## Description\n\nText.\n\n## Comments\n\nNotes.\n";
assert.match(render(sectionCard), /data-checklist-action="first"/);
assert.equal(
  edit(sectionCard, { type: "add", position: "first", text: "Initial to-do" }),
  sectionCard.replace("## Description\n", "## Description\n\n- [ ] Initial to-do\n")
);
assert.equal(edit(sectionCard, { type: "add", position: "first", text: "a\nb" }), sectionCard);

const quoteCard = "# Task\n\n- [ ] Plain\n\n> - [ ] Quoted\n>   - [ ] Nested\n";
assert.equal(
  edit(quoteCard, {
    type: "move",
    itemId: itemId(quoteCard, "Quoted"),
    position: "after",
    targetId: itemId(quoteCard, "Plain"),
  }),
  "# Task\n\n- [ ] Plain\n- [ ] Quoted\n  - [ ] Nested\n\n"
);

const metadataCard = "# Task\n\n- [ ] Parent\nOwner: example\n  - [ ] Subitem\n";
assert.equal(
  edit(metadataCard, { type: "remove", itemId: itemId(metadataCard, "Parent") }),
  metadataCard,
  "a structural edit cannot remove a property excluded from the preview"
);

const multilineCard = [
  "# Task",
  "",
  "- [ ] Step with **formatting**",
  "",
  "  More context.",
  "",
  "  ```text",
  "  data",
  "  ```",
  "",
  "## Other",
  "",
  "- [ ] Parent",
  "",
].join("\n");
const multilineMoved = edit(multilineCard, {
  type: "move",
  itemId: itemId(multilineCard, "Step with **formatting**"),
  position: "child",
  targetId: itemId(multilineCard, "Parent"),
});
assert.match(multilineMoved, /- \[ \] Parent\n  - \[ \] Step with \*\*formatting\*\*\n\n    More context\.\n\n    ```text\n    data\n    ```/);
assert.match(render(multilineMoved), /<strong>formatting<\/strong>/);

const compactCard = "# Task\n\n- - [ ] Inline subitem\n";
assert.equal(
  edit(compactCard, { type: "toggle", itemId: itemId(compactCard, "Inline subitem"), checked: true }),
  compactCard.replace("[ ]", "[x]")
);
const editCard = "# Task\r\n\r\n- [X] Keep **formatting**  \r\n  And the next line.\r\n  - [ ] Child\r\n";
const editItem = itemId(editCard, "Keep **formatting**");
assert.equal(readChecklistItemText(editCard, fileName, editItem), "Keep **formatting**");
assert.equal(
  edit(editCard, { type: "editText", itemId: editItem, text: "Updated label" }),
  editCard.replace("Keep **formatting**", "Updated label"),
  "editing preserves the checkbox, hard break, continuation, subitems, and CRLF"
);
assert.equal(edit(editCard, { type: "editText", itemId: editItem, text: "bad\nline" }), editCard);
const emptyLabel = "# Task\n\n- [ ]\n";
assert.equal(
  edit(emptyLabel, { type: "editText", itemId: itemId(emptyLabel, "To-do"), text: "New label" }),
  "# Task\n\n- [ ] New label\n"
);
const emptyBullet = "# Task\n\n- [ ] To-do\n-\n";
assert.equal(
  edit(emptyBullet, { type: "add", position: "listEnd", targetId: listIds(emptyBullet)[0], text: "Tail" }),
  "# Task\n\n- [ ] To-do\n-\n- [ ] Tail\n"
);

console.log("Task checklist tests passed");
