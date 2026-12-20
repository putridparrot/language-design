// Piper documentation site: syntax highlighting, copy buttons and the "On this page" list. No dependencies.
(function () {
  "use strict";

  const KEYWORDS = new Set((
    "fn let mut const if else while for in by return break continue record struct enum match trait extend static " +
    "this base null is namespace using private public protected try catch finally defer throw out ref true false " +
    "async await yield class abstract sealed virtual override operator type newtype prop get set init requires " +
    "test lock event params typeof nameof and not runs " +
    // keywords added by the plugins shown on this site
    "actor on emit persisted by transient snapshot every statemachine initial state enter exit services singleton scoped " +
    "transient endpoints policies authorize anonymous ratelimit parallel concurrency server deploy role to"
  ).split(" "));

  const BUILTIN_TYPES = new Set(
    "int long double bool string char object byte sbyte short ushort uint ulong float decimal unit void var".split(" ")
  );

  const PIPER = new RegExp([
    /(\/\/[^\n]*|\/\*[\s\S]*?\*\/)/.source,                       // 1 comment
    /(\$*"""[\s\S]*?"""+)/.source,                                 // 2 raw string
    /(\$?"(?:\\.|[^"\\\n])*")/.source,                             // 3 string
    /('(?:\\.|[^'\\\n])')/.source,                                 // 4 char
    /(\b0[xX][0-9A-Fa-f_]+\b|\b0[bB][01_]+\b|\b\d[\d_]*(?:\.\d[\d_]*)?(?:[eE][+-]?\d+)?(?:ms|min|days|day|s|h|UL|[LUFDMfdm])?\b)/.source, // 5 number
    /([A-Za-z_]\w*)/.source,                                       // 6 identifier
  ].join("|"), "g");

  const JSON_RE = /(\/\/[^\n]*)|("(?:\\.|[^"\\\n])*")(\s*:)?|(-?\b\d+(?:\.\d+)?\b)|\b(true|false|null)\b/g;
  const SHELL_RE = /(#[^\n]*|\/\/[^\n]*)|(^|\n)(\s*)(\$ )?(piper|dotnet|git|cd|npm|npx|code|docker)\b|(?<![\w/.-])(--?[A-Za-z][\w-]*)/g;
  const XML_RE = /(<!--[\s\S]*?-->)|(<\/?)([\w.:-]+)|([\w.:-]+)(=)("[^"]*")|(\/?>)/g;
  const YAML_RE = /(#[^\n]*)|(^|\n)([ \t]*(?:- )*)([\w.\/-]+)(:)|("(?:\\.|[^"\\\n])*")|(\b\d+\b)/g;

  function esc(text) {
    return text.replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;");
  }

  function span(cls, text) {
    return '<span class="tok-' + cls + '">' + esc(text) + "</span>";
  }

  function highlightPiper(src) {
    let out = "";
    let last = 0;
    PIPER.lastIndex = 0;
    let m;
    while ((m = PIPER.exec(src)) !== null) {
      out += esc(src.slice(last, m.index));
      last = PIPER.lastIndex;
      if (m[1]) out += span("c", m[1]);
      else if (m[2] || m[3] || m[4]) out += span("s", m[0]);
      else if (m[5]) out += span("n", m[5]);
      else if (m[6]) {
        const word = m[6];
        const rest = src.slice(PIPER.lastIndex);
        if (KEYWORDS.has(word)) out += span("k", word);
        else if (BUILTIN_TYPES.has(word)) out += span("t", word);
        else if (/^\s*\(/.test(rest) || /^<[\w\s,<>?\[\]]*>\s*\(/.test(rest)) out += span("f", word);
        else if (/^[A-Z]/.test(word)) out += span("t", word);
        else out += esc(word);
      }
    }
    return out + esc(src.slice(last));
  }

  function highlightJson(src) {
    let out = "";
    let last = 0;
    JSON_RE.lastIndex = 0;
    let m;
    while ((m = JSON_RE.exec(src)) !== null) {
      out += esc(src.slice(last, m.index));
      last = JSON_RE.lastIndex;
      if (m[1]) out += span("c", m[1]);
      else if (m[2]) out += m[3] ? span("p", m[2]) + esc(m[3]) : span("s", m[2]);
      else if (m[4]) out += span("n", m[4]);
      else if (m[5]) out += span("k", m[5]);
    }
    return out + esc(src.slice(last));
  }

  function highlightShell(src) {
    let out = "";
    let last = 0;
    SHELL_RE.lastIndex = 0;
    let m;
    while ((m = SHELL_RE.exec(src)) !== null) {
      out += esc(src.slice(last, m.index));
      last = SHELL_RE.lastIndex;
      if (m[1]) out += span("c", m[1]);
      else if (m[5]) out += esc((m[2] || "") + (m[3] || "") + (m[4] || "")) + span("f", m[5]);
      else if (m[6]) out += span("n", m[6]);
    }
    return out + esc(src.slice(last));
  }

  function highlightXml(src) {
    let out = "";
    let last = 0;
    XML_RE.lastIndex = 0;
    let m;
    while ((m = XML_RE.exec(src)) !== null) {
      out += esc(src.slice(last, m.index));
      last = XML_RE.lastIndex;
      if (m[1]) out += span("c", m[1]);
      else if (m[3]) out += esc(m[2]) + span("k", m[3]);
      else if (m[4]) out += span("p", m[4]) + esc(m[5]) + span("s", m[6]);
      else out += esc(m[0]);
    }
    return out + esc(src.slice(last));
  }

  function highlightYaml(src) {
    let out = "";
    let last = 0;
    YAML_RE.lastIndex = 0;
    let m;
    while ((m = YAML_RE.exec(src)) !== null) {
      out += esc(src.slice(last, m.index));
      last = YAML_RE.lastIndex;
      if (m[1]) out += span("c", m[1]);
      else if (m[4]) out += esc(m[2] + m[3]) + span("p", m[4]) + esc(m[5]);
      else if (m[6]) out += span("s", m[6]);
      else if (m[7]) out += span("n", m[7]);
    }
    return out + esc(src.slice(last));
  }

  const HIGHLIGHTERS = {
    "lang-piper": highlightPiper,
    "lang-json": highlightJson,
    "lang-shell": highlightShell,
    "lang-xml": highlightXml,
    "lang-yaml": highlightYaml,
  };

  function decorateCode() {
    document.querySelectorAll("pre > code").forEach(function (code) {
      // Code is written in the page flush-left after its opening tag; drop the first newline if there is one.
      const text = code.textContent.replace(/^\n/, "").replace(/\s+$/, "");
      const lang = Object.keys(HIGHLIGHTERS).find(function (c) { return code.classList.contains(c); });
      code.innerHTML = lang ? HIGHLIGHTERS[lang](text) : esc(text);

      const pre = code.parentElement;
      const wrap = document.createElement("div");
      wrap.className = "code";
      pre.parentNode.insertBefore(wrap, pre);
      wrap.appendChild(pre);

      if (!code.classList.contains("no-copy") && navigator.clipboard) {
        const button = document.createElement("button");
        button.className = "copy";
        button.type = "button";
        button.textContent = "Copy";
        button.addEventListener("click", function () {
          navigator.clipboard.writeText(text).then(function () {
            button.textContent = "Copied";
            setTimeout(function () { button.textContent = "Copy"; }, 1200);
          });
        });
        wrap.appendChild(button);
      }
    });
  }

  function slug(text) {
    return text.toLowerCase().replace(/[`'’"]/g, "").replace(/[^a-z0-9]+/g, "-").replace(/^-|-$/g, "");
  }

  function buildToc() {
    const toc = document.querySelector(".toc ol");
    if (!toc) return;
    const headings = Array.from(document.querySelectorAll("main h2"));
    const links = [];
    headings.forEach(function (h) {
      if (!h.id) h.id = slug(h.textContent);
      const li = document.createElement("li");
      const a = document.createElement("a");
      a.href = "#" + h.id;
      a.textContent = h.textContent;
      li.appendChild(a);
      toc.appendChild(li);
      links.push(a);
    });
    document.querySelectorAll("main h3:not([id])").forEach(function (h) { h.id = slug(h.textContent); });
    // A "#" beside each heading, shown on hover, to link to it.
    document.querySelectorAll("main h2[id], main h3[id]").forEach(function (h) {
      const a = document.createElement("a");
      a.className = "anchor";
      a.href = "#" + h.id;
      a.textContent = "#";
      a.setAttribute("aria-label", "Link to this section");
      h.appendChild(a);
    });

    if (!("IntersectionObserver" in window) || headings.length === 0) return;
    const visible = new Set();
    const observer = new IntersectionObserver(function (entries) {
      entries.forEach(function (e) {
        if (e.isIntersecting) visible.add(e.target); else visible.delete(e.target);
      });
      let current = null;
      for (const h of headings) {
        if (visible.has(h)) { current = h; break; }
      }
      if (!current) {
        // Between headings: the last one above the viewport.
        for (const h of headings) {
          if (h.getBoundingClientRect().top < 120) current = h;
        }
      }
      links.forEach(function (a) { a.classList.toggle("current", current !== null && a.hash === "#" + current.id); });
    }, { rootMargin: "-60px 0px -60% 0px" });
    headings.forEach(function (h) { observer.observe(h); });
  }

  function markActiveNav() {
    // Compare without ".html": opened from disk the path is install.html, but Cloudflare Pages serves it as /install.
    const name = function (path) { return (path.split("/").pop() || "index").replace(/\.html$/, ""); };
    const page = name(location.pathname);
    document.querySelectorAll(".site-nav a").forEach(function (a) {
      if (name(a.getAttribute("href")) === page) a.classList.add("active");
    });
  }

  document.addEventListener("DOMContentLoaded", function () {
    decorateCode();
    buildToc();
    markActiveNav();
  });
})();
