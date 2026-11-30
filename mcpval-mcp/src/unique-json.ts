export function parseUniqueJson(raw: string, maximumDepth: number, allowArrays = false): unknown {
  const parsed: unknown = JSON.parse(raw);
  const scopes: (Set<string> | null)[] = [];
  for (const token of raw.matchAll(/"(?:[^"\\]|\\.)*"|[{}[\]]/g)) {
    if (token[0] === "{") {
      if (scopes.length >= maximumDepth) throw new Error("JSON nesting exceeds the allowed shape.");
      scopes.push(new Set());
    } else if (token[0] === "}" || (allowArrays && token[0] === "]")) scopes.pop();
    else if (token[0] === "[" && allowArrays) {
      if (scopes.length >= maximumDepth) throw new Error("JSON nesting exceeds the allowed shape.");
      scopes.push(null);
    } else if (token[0] === "[" || token[0] === "]") throw new Error("JSON arrays are not allowed here.");
    else if (/^\s*:/.test(raw.slice(token.index! + token[0].length))) {
      const key: string = JSON.parse(token[0]);
      const scope = scopes.at(-1);
      if (!scope || scope.has(key)) throw new Error("Duplicate JSON property.");
      scope.add(key);
    }
  }
  return parsed;
}
