import MarkdownIt from "markdown-it";
import type Token from "markdown-it/lib/token";
import { parseTaskMarkdown } from "./task-metadata";

type ChecklistPosition = "before" | "after" | "child" | "listEnd";

export type ChecklistEdit =
  | { type: "toggle"; itemId: number; checked: boolean }
  | { type: "editText"; itemId: number; text: string }
  | { type: "remove"; itemId: number }
  | { type: "add"; position: "first" | "child" | "listEnd"; targetId?: number; text: string }
  | { type: "move"; itemId: number; position: ChecklistPosition; targetId: number };

type LineRange = {
  start: number;
  end: number;
  contiguous: boolean;
};

type ItemPrefix = {
  text: string;
  quote: string;
  quoteDepth: number;
  contentIndent: number;
};

type ChecklistList = {
  id: number;
  parentItemId: number | undefined;
  range: LineRange;
  close: number;
  prefix: ItemPrefix | null;
  hasTasks: boolean;
};

type ChecklistItem = {
  id: number;
  listId: number;
  range: LineRange;
  prefix: ItemPrefix;
  checked: boolean;
  inline: Token;
};

type Placement = {
  line: number;
  prefix: ItemPrefix;
  listId: number | undefined;
  anchor: number;
};

const markdown = new MarkdownIt({ html: false, linkify: true });
const taskMarker = /^\[([ xX])\](?=[ \t\n]|$)/;
const quoteMarker = /^[ \t]*>[ \t]?/;

function indentationWidth(text: string): number {
  let column = 0;
  for (const character of text) {
    column += character === "\t" ? 4 - column % 4 : 1;
  }
  return column;
}

function readItemPrefix(line: string, markerCount = 1): ItemPrefix | null {
  const quote = /^(?:[ \t]*>[ \t]?)+/.exec(line)?.[0] ?? "";
  let end = quote.length;
  for (let count = 0; count < markerCount; count += 1) {
    const marker = /^[ \t]*(?:[-+*]|\d{1,9}[.)])(?:[ \t]+|$)/.exec(line.slice(end));
    if (!marker) {
      return null;
    }
    end += marker[0].length;
  }
  const text = line.slice(0, end);
  return {
    text,
    quote,
    quoteDepth: (quote.match(/>/g) ?? []).length,
    contentIndent: indentationWidth(text) - indentationWidth(quote),
  };
}

function parseChecklist(text: string, fileName: string) {
  const { body, bodyLineNumbers } = parseTaskMarkdown(text, fileName);
  const lines = text.split(/\r?\n/);
  const env = {};
  const tokens = markdown.parse(body, env);
  const lists = new Map<number, ChecklistList>();
  const items = new Map<number, ChecklistItem>();
  const listStack: ChecklistList[] = [];
  const itemStack: number[] = [];
  let firstItemLine = bodyLineNumbers[0] ?? lines.length - Number(lines[lines.length - 1] === "");

  const sourceRange = (token: Token): LineRange => {
    const [first, end] = token.map!;
    let last = end - 1;
    while (last > first && /^(?:[ \t]*>)*[ \t]*$/.test(lines[bodyLineNumbers[last]])) {
      last -= 1;
    }
    const start = bodyLineNumbers[first];
    const endLine = bodyLineNumbers[last] + 1;
    return { start, end: endLine, contiguous: endLine - start === last - first + 1 };
  };

  for (const [id, token] of tokens.entries()) {
    if (token.type === "heading_open" && token.level === 0 &&
        tokens[id + 1]?.content.trim().toLowerCase() === "description") {
      firstItemLine = sourceRange(token).end;
    }
    if (token.type === "bullet_list_open" || token.type === "ordered_list_open") {
      const list = {
        id,
        parentItemId: itemStack[itemStack.length - 1],
        range: sourceRange(token),
        close: -1,
        prefix: null,
        hasTasks: false,
      };
      listStack.push(list);
      lists.set(id, list);
    } else if (token.type === "bullet_list_close" || token.type === "ordered_list_close") {
      listStack.pop()!.close = id;
    } else if (token.type === "list_item_close") {
      itemStack.pop();
    } else if (token.type === "list_item_open") {
      const list = listStack[listStack.length - 1];
      const range = sourceRange(token);
      const line = lines[range.start];
      const compactParents = itemStack.filter((parent) => tokens[parent].map?.[0] === token.map?.[0]).length;
      itemStack.push(id);
      const prefix = readItemPrefix(line, compactParents + 1);
      if (!prefix) {
        continue;
      }
      if (compactParents === 0) {
        list.prefix = /[ \t]$/.test(prefix.text)
          ? prefix
          : { ...prefix, text: prefix.text + " ", contentIndent: prefix.contentIndent + 1 };
      }
      const inline = tokens[id + 2];
      const marker = taskMarker.exec(line.slice(prefix.text.length));
      if (!marker || tokens[id + 1]?.type !== "paragraph_open" ||
          inline?.type !== "inline" || inline.map?.[0] !== token.map?.[0] ||
          !taskMarker.test(inline.content)) {
        continue;
      }
      list.hasTasks = true;
      // Compact nested items share their parent's source line.
      range.contiguous &&= compactParents === 0;
      items.set(id, { id, listId: list.id, range, prefix, checked: marker[1] !== " ", inline });
    }
  }
  return { body, env, tokens, lines, lists, items, firstItemLine };
}

export function renderMarkdownWithTaskLists(text: string, fileName: string): {
  bodyHtml: string;
  bodyLineCount: number;
} {
  const { body, env, tokens, lists, items } = parseChecklist(text, fileName);
  const TokenClass = new markdown.core.State("", markdown, env).Token;
  const htmlToken = (type: "html_block" | "html_inline", content: string) => {
    const token = new TokenClass(type, "", 0);
    token.content = content;
    return token;
  };
  for (const item of items.values()) {
    tokens[item.id].attrJoin("class", "checklist-item");
    tokens[item.id].attrSet("data-checklist-item", String(item.id));
    const labelMarkdown = item.inline.content.slice(3).replace(/^[ \t]+/, "");
    const children = markdown.parseInline(labelMarkdown, env)[0].children ?? [];
    item.inline.children = children;
    const label = markdown.utils.escapeHtml(labelMarkdown.split("\n", 1)[0].trim());
    const editButton = `<button class="checklist-button" type="button" data-checklist-action="editText" data-checklist-id="${item.id}" title="Edit to-do" aria-label="Edit to-do">✎</button>`;
    const checklistControls = item.range.contiguous
      ? `<button class="checklist-button" type="button" data-checklist-action="child" data-checklist-id="${item.id}" title="Add or drop a subitem" aria-label="Add subitem">↳+</button><button class="checklist-button" type="button" data-checklist-action="remove" data-checklist-id="${item.id}" title="Delete item and its subitems" aria-label="Delete item">×</button>`
      : "";
    const handle = item.range.contiguous
      ? `<span class="checklist-handle" draggable="true" data-checklist-grip="${item.id}" title="Drag to move item" aria-hidden="true">⠿</span>`
      : "";
    children.unshift(htmlToken("html_inline",
      `<span class="checklist-row"${item.range.contiguous ? ` data-checklist-row="${item.id}"` : ""}>${handle}<input class="task-list-checkbox" type="checkbox" data-task-index="${item.id}" aria-label="${label || "To-do"}"${item.checked ? " checked" : ""} /> <span class="checklist-label">`
    ));
    children.push(htmlToken("html_inline", `</span>${editButton}${checklistControls}</span>`));
  }

  const footers = new Map<number, string>();
  for (const list of lists.values()) {
    if (list.hasTasks && list.prefix) {
      footers.set(list.close, `<li class="checklist-footer"><button class="checklist-add" type="button" data-checklist-action="listEnd" data-checklist-id="${list.id}" title="Add or drop a to-do here">+ Add to-do</button></li>\n`);
    }
  }
  const rendered = markdown.renderer.render(tokens.flatMap((token, index) => {
    const footer = footers.get(index);
    return footer ? [htmlToken("html_block", footer), token] : [token];
  }), markdown.options, env);
  const addFirst = footers.size === 0
    ? '<button class="checklist-add" type="button" data-checklist-action="first">+ Add to-do</button>'
    : "";
  return {
    bodyHtml: rendered + addFirst,
    bodyLineCount: body.split("\n").filter((line) => line.trim().length > 0).length,
  };
}

function resolvePlacement(
  model: ReturnType<typeof parseChecklist>,
  position: ChecklistPosition,
  targetId: number | undefined
): Placement | null {
  if (targetId === undefined) {
    return null;
  }
  if (position === "listEnd") {
    const list = model.lists.get(targetId);
    return list?.hasTasks && list.prefix
      ? { line: list.range.end, prefix: list.prefix, listId: list.id, anchor: list.range.start }
      : null;
  }
  const item = model.items.get(targetId);
  if (!item?.range.contiguous) {
    return null;
  }
  if (position === "before" || position === "after") {
    return {
      line: position === "before" ? item.range.start : item.range.end,
      prefix: item.prefix,
      listId: item.listId,
      anchor: item.range.start,
    };
  }
  if (position === "child") {
    const childLists = Array.from(model.lists.values()).filter((list) =>
      list.parentItemId === item.id && list.prefix?.quote === item.prefix.quote
    );
    const existing = childLists[childLists.length - 1];
    const prefix = existing?.prefix ?? readItemPrefix(
      item.prefix.quote + " ".repeat(item.prefix.contentIndent) + "- "
    )!;
    return {
      line: existing?.range.end ?? item.range.end,
      prefix,
      listId: existing?.id,
      anchor: item.range.start,
    };
  }
  return null;
}

function reindentItem(lines: string[], from: ItemPrefix, to: ItemPrefix): string[] {
  if (from.text === to.text) {
    return lines;
  }
  return lines.map((line, index) => {
    if (index === 0) {
      return to.text + line.slice(from.text.length);
    }
    let inner = line;
    for (let depth = 0; depth < from.quoteDepth; depth += 1) {
      inner = inner.replace(quoteMarker, "");
    }
    if (!inner.trim()) {
      return to.quote.trimEnd();
    }
    const leading = /^[ \t]*/.exec(inner)![0];
    const outside = line.slice(0, line.length - inner.length);
    const indent = indentationWidth(outside + leading) - indentationWidth(outside);
    const relative = Math.max(0, indent - from.contentIndent);
    return to.quote + " ".repeat(to.contentIndent + relative) + inner.slice(leading.length);
  });
}

function itemLabel(line: string, item: ChecklistItem) {
  const markerEnd = item.prefix.text.length + 3;
  const padding = /^[ \t]*/.exec(line.slice(markerEnd))![0];
  const start = markerEnd + padding.length;
  const text = line.slice(start).trimEnd();
  return { text, start, end: start + text.length, needsSpace: padding.length === 0 };
}

export function readChecklistItemText(
  text: string, fileName: string, itemId: number
): string | null {
  const { lines, items } = parseChecklist(text, fileName);
  const item = items.get(itemId);
  return item ? itemLabel(lines[item.range.start], item).text : null;
}

export function applyChecklistEdit(text: string, fileName: string, edit: ChecklistEdit): string {
  const model = parseChecklist(text, fileName);
  const { lines, items } = model;
  const eol = text.includes("\r\n") ? "\r\n" : "\n";
  let label = "";
  if (edit.type === "add" || edit.type === "editText") {
    label = typeof edit.text === "string" ? edit.text.trim() : "";
    if (!label || /[\r\n\0]/.test(label)) {
      return text;
    }
  }
  if (edit.type === "add") {
    if (edit.position === "first") {
      const index = model.firstItemLine;
      const before = index > 0 && lines[index - 1].trim() ? [""] : [];
      const after = index < lines.length && lines[index].trim() ? [""] : [];
      lines.splice(index, 0, ...before, "- [ ] " + label, ...after);
    } else {
      const target = resolvePlacement(model, edit.position, edit.targetId);
      if (!target) {
        return text;
      }
      lines.splice(target.line, 0, target.prefix.text + "[ ] " + label);
    }
    return lines.join(eol);
  }

  const item = items.get(edit.itemId);
  if (!item) {
    return text;
  }
  const { start, end, contiguous } = item.range;
  if (edit.type === "toggle" && typeof edit.checked === "boolean") {
    if (edit.checked === item.checked) {
      return text;
    }
    const marker = item.prefix.text.length + 1;
    lines[start] = lines[start].slice(0, marker) + (edit.checked ? "x" : " ") + lines[start].slice(marker + 1);
  } else if (edit.type === "editText") {
    const line = lines[start];
    const current = itemLabel(line, item);
    if (current.text === label) {
      return text;
    }
    const separator = current.needsSpace ? " " : "";
    lines[start] = line.slice(0, current.start) + separator + label + line.slice(current.end);
  } else if (edit.type === "remove" && contiguous) {
    lines.splice(start, end - start);
  } else if (edit.type === "move" && contiguous) {
    const target = resolvePlacement(model, edit.position, edit.targetId);
    if (!target) {
      return text;
    }
    const sameList = target.listId === item.listId;
    const insideSource = target.anchor >= start && target.anchor < end &&
      !(edit.position === "listEnd" && sameList);
    if (insideSource || (target.line > start && target.line < end) ||
        (sameList && (target.line === start || target.line === end))) {
      return text;
    }
    const moved = reindentItem(lines.splice(start, end - start), item.prefix, target.prefix);
    const index = target.line >= end ? target.line - (end - start) : target.line;
    lines.splice(index, 0, ...moved);
  } else {
    return text;
  }
  return lines.join(eol);
}
