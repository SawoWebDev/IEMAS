import { useEffect, useMemo, useRef, useState } from "react";
import { useNavigate } from "react-router-dom";
import { MENU, NAV_SECTIONS } from "./navigation";

interface Entry {
  /** Where it opens: the menu entry's address, with ?tab= for a tab. */
  to: string;
  title: string;
  /** The menu entry it lives in, shown small beside the title. */
  where: string;
  /** Lower-case words the search matches against (names, what it is for, typical tasks). */
  haystack: string;
  titleLower: string;
}

/** Every page and tab in the CMS, with the words people are likely to type: its name, its menu group, and its help text. */
function buildIndex(): Entry[] {
  const helpByPath = new Map<string, { help: string; tasks: string; group: string; label: string }>();
  for (const section of NAV_SECTIONS) {
    for (const item of section.items) {
      helpByPath.set(item.path, { help: item.help, tasks: (item.tasks ?? []).join(" "), group: section.label, label: item.label });
    }
  }

  const entries: Entry[] = [];
  for (const m of MENU) {
    if (!m.tabs) {
      const h = helpByPath.get(m.path);
      entries.push(make(m.path, m.label, "", [m.label, h?.group, h?.help, h?.tasks]));
      continue;
    }
    for (const t of m.tabs) {
      const h = helpByPath.get(t.legacyPath);
      const to = `${m.path}?tab=${t.id}`;
      // The old menu's group name ("People & Devices", "Email", ...) and page name stay searchable.
      entries.push(make(to, t.label, m.label, [t.label, m.label, h?.label, h?.group, h?.help, h?.tasks]));
    }
  }
  return entries;
}

function make(to: string, title: string, where: string, words: (string | undefined)[]): Entry {
  return { to, title, where, titleLower: title.toLowerCase(), haystack: words.filter(Boolean).join(" ").toLowerCase() };
}

function score(entry: Entry, tokens: string[]): number {
  let total = 0;
  for (const t of tokens) {
    if (entry.titleLower === t) total += 12;
    else if (entry.titleLower.startsWith(t)) total += 8;
    else if (entry.titleLower.includes(t)) total += 6;
    else if (entry.haystack.includes(t)) total += 2;
    else return 0; // every word typed must match something
  }
  return total;
}

/** Header search: type a page or tab name (or what you want to do) and jump straight to it. Ctrl+K or "/" focuses it. */
export default function HeaderSearch() {
  const navigate = useNavigate();
  const inputRef = useRef<HTMLInputElement>(null);
  const boxRef = useRef<HTMLDivElement>(null);
  const [query, setQuery] = useState("");
  const [open, setOpen] = useState(false);
  const [active, setActive] = useState(0);
  const index = useMemo(buildIndex, []);

  const results = useMemo(() => {
    const tokens = query.toLowerCase().split(/\s+/).filter(Boolean);
    if (tokens.length === 0) return [];
    return index
      .map((e) => ({ e, s: score(e, tokens) }))
      .filter((r) => r.s > 0)
      .sort((a, b) => b.s - a.s)
      .slice(0, 8)
      .map((r) => r.e);
  }, [query, index]);

  useEffect(() => setActive(0), [query]);

  useEffect(() => {
    function onKey(e: KeyboardEvent) {
      const typing = /^(input|textarea|select)$/i.test((e.target as HTMLElement)?.tagName ?? "") || (e.target as HTMLElement)?.isContentEditable;
      if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === "k") {
        e.preventDefault();
        inputRef.current?.focus();
        inputRef.current?.select();
      } else if (e.key === "/" && !typing) {
        e.preventDefault();
        inputRef.current?.focus();
      }
    }
    function onDown(e: MouseEvent) {
      if (boxRef.current && !boxRef.current.contains(e.target as Node)) setOpen(false);
    }
    window.addEventListener("keydown", onKey);
    window.addEventListener("mousedown", onDown);
    return () => {
      window.removeEventListener("keydown", onKey);
      window.removeEventListener("mousedown", onDown);
    };
  }, []);

  function go(entry: Entry) {
    navigate(entry.to);
    setQuery("");
    setOpen(false);
    inputRef.current?.blur();
  }

  function onKeyDown(e: React.KeyboardEvent) {
    if (e.key === "ArrowDown") { e.preventDefault(); setActive((a) => Math.min(a + 1, results.length - 1)); }
    else if (e.key === "ArrowUp") { e.preventDefault(); setActive((a) => Math.max(a - 1, 0)); }
    else if (e.key === "Enter" && results[active]) { e.preventDefault(); go(results[active]); }
    else if (e.key === "Escape") { setOpen(false); inputRef.current?.blur(); }
  }

  return (
    <div ref={boxRef} className="header-search" role="search">
      <svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true" className="header-search-icon">
        <circle cx="11" cy="11" r="7" /><path d="m20 20-3.5-3.5" />
      </svg>
      <input ref={inputRef} value={query} placeholder="Search pages… (Ctrl+K)" aria-label="Search the CMS pages"
        onChange={(e) => { setQuery(e.target.value); setOpen(true); }} onFocus={() => setOpen(true)} onKeyDown={onKeyDown} />
      {open && query.trim() !== "" && (
        <ul className="header-search-results" role="listbox">
          {results.length === 0 && <li className="header-search-empty">Nothing matches "{query}".</li>}
          {results.map((r, i) => (
            <li key={r.to} role="option" aria-selected={i === active} className={i === active ? "active" : ""}
              onMouseEnter={() => setActive(i)} onMouseDown={(e) => { e.preventDefault(); go(r); }}>
              <span className="header-search-title">{r.title}</span>
              {r.where && <span className="header-search-where">{r.where}</span>}
            </li>
          ))}
        </ul>
      )}
    </div>
  );
}
