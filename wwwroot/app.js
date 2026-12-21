const STARTER_TEMPLATES = {
  c: `#include <stdio.h>

int main(void) {
    
    return 0;
}
`,
  python: `def main():
    pass


if __name__ == "__main__":
    main()
`,
  cpp: `#include <iostream>
using namespace std;

int main() {
    
    return 0;
}
`,
  java: `import java.util.*;

public class Main {
    public static void main(String[] args) {
        
    }
}
`,
};

const LEGACY_PLACEHOLDERS = [
  `#include <stdio.h>\n\nint main() {\n    printf("Hello, World!\\n");\n    return 0;\n}`,
  `def main():\n    print("Hello, World!")\n\nif __name__ == "__main__":\n    main()`,
  `#include <iostream>\nusing namespace std;\n\nint main() {\n    cout << "Hello, World!" << endl;\n    return 0;\n}`,
  `public class Main {\n    public static void main(String[] args) {\n        System.out.println("Hello, World!");\n    }\n}`,
];

const DEFAULT_FILENAMES = {
  c: "main.c",
  python: "main.py",
  cpp: "main.cpp",
  java: "Main.java",
};

const state = {
  sessionId: sessionStorage.getItem("moodle_session_id") || "",
  authMode: "creds",
  courses: [],
  courseDetail: null,
  selectedTask: null,
  filter: "all",
  search: "",
  // verifiedDoneMap strictly reflects live Moodle 10/10 verification (never manual/stale bookmarks)
  verifiedDoneMap: JSON.parse(localStorage.getItem("moodle_verified_done_map") || "{}"),
  bookmarkMap: JSON.parse(localStorage.getItem("moodle_done_map") || "{}"),
  gradeMap: JSON.parse(localStorage.getItem("moodle_grade_map") || "{}"),
  vplFileMap: JSON.parse(localStorage.getItem("moodle_vpl_file_map") || "{}"),
  draftMap: JSON.parse(localStorage.getItem("moodle_draft_map") || "{}"),
  tickedMap: JSON.parse(localStorage.getItem("moodle_ticked_map") || "{}"),
  maxMaryOpen: false,
  apiCallsCount: 0,
  apiCallsOk: 0,
  apiCallsFailed: 0,
  draftSaveTimer: null,
  geminiInFlight: false,
  geminiFixCache: new Map(),
  quizCache: {},
  quizGeminiCache: JSON.parse(localStorage.getItem("moodle_quiz_gemini_cache") || "{}"),
  keyVault: loadInitialKeyVault(),
  activeKeyId: localStorage.getItem("moodle_active_key_id") || "",
  autoRotateKeys: localStorage.getItem("moodle_auto_rotate_keys") !== "false",
  lastMoodleBaseUrl: localStorage.getItem("moodle_last_base_url") || "https://grietmoodle.com/moodle",
  keepAliveTimer: null,
  lastGeminiCode: "",
  lastRunError: "",
  hailRunning: false,
  hailAbort: null,
};

function loadInitialKeyVault() {
  try {
    const parsed = JSON.parse(localStorage.getItem("moodle_gemini_keys_vault") || "[]");
    if (Array.isArray(parsed) && parsed.length > 0) return parsed;
  } catch {}
  const legacyKey = (localStorage.getItem("moodle_gemini_key") || "").trim();
  if (legacyKey) {
    const migrated = [{ id: "k_legacy", label: "Key 1", key: legacyKey }];
    localStorage.setItem("moodle_gemini_keys_vault", JSON.stringify(migrated));
    localStorage.setItem("moodle_active_key_id", "k_legacy");
    return migrated;
  }
  return [];
}

function getActiveKeyEntry() {
  if (!state.keyVault.length) return null;
  return state.keyVault.find((k) => k.id === state.activeKeyId) || state.keyVault[0];
}

function getActiveGeminiKey() {
  return getActiveKeyEntry()?.key?.trim() || "";
}

function maskApiKey(k) {
  const s = (k || "").trim();
  if (s.length <= 10) return "••••";
  return `${s.slice(0, 4)}...${s.slice(-4)}`;
}

function saveKeyVault() {
  localStorage.setItem("moodle_gemini_keys_vault", JSON.stringify(state.keyVault));
  localStorage.setItem("moodle_active_key_id", state.activeKeyId);
  renderKeyVaultUi();
}

function renderKeyVaultUi() {
  const sel = el("gemini-key-select");
  if (sel) {
    sel.innerHTML = "";
    if (state.keyVault.length === 0) {
      const emptyOpt = document.createElement("option");
      emptyOpt.value = "";
      emptyOpt.textContent = "🔑 No API key — Add";
      sel.appendChild(emptyOpt);
    } else {
      const active = getActiveKeyEntry();
      if (active) state.activeKeyId = active.id;
      state.keyVault.forEach((entry) => {
        const opt = document.createElement("option");
        opt.value = entry.id;
        opt.textContent = `${entry.label} (${maskApiKey(entry.key)})`;
        sel.appendChild(opt);
      });
      const addOpt = document.createElement("option");
      addOpt.value = "__manage__";
      addOpt.textContent = "+ Add / Manage Keys...";
      sel.appendChild(addOpt);
      sel.value = state.activeKeyId;
    }
  }

  const list = el("saved-keys-list");
  if (list) {
    if (state.keyVault.length === 0) {
      list.innerHTML = `<div class="muted" style="padding:6px 0">No saved keys yet. Paste your first Gemini key above.</div>`;
    } else {
      list.innerHTML = "";
      state.keyVault.forEach((entry) => {
        const row = document.createElement("div");
        row.className = "saved-key-item" + (entry.id === state.activeKeyId ? " active" : "");
        row.innerHTML = `
          <div class="saved-key-meta">
            <strong>${escapeHtml(entry.label)}</strong>
            <span class="saved-key-mask">${escapeHtml(maskApiKey(entry.key))}</span>
          </div>
          <div style="display:flex;gap:5px;">
            <button type="button" class="btn ghost tiny use-key-btn">${entry.id === state.activeKeyId ? "✓ Active" : "Use"}</button>
            <button type="button" class="btn danger tiny del-key-btn" title="Remove key">✕</button>
          </div>
        `;
        row.querySelector(".use-key-btn").addEventListener("click", () => {
          state.activeKeyId = entry.id;
          saveKeyVault();
        });
        row.querySelector(".del-key-btn").addEventListener("click", () => {
          state.keyVault = state.keyVault.filter((k) => k.id !== entry.id);
          if (state.activeKeyId === entry.id) {
            state.activeKeyId = state.keyVault[0]?.id || "";
          }
          saveKeyVault();
        });
        list.appendChild(row);
      });
    }
  }
}

function rotateToNextKey(failedKey) {
  if (!state.autoRotateKeys || state.keyVault.length < 2) return null;
  const curIdx = state.keyVault.findIndex((k) => k.key.trim() === failedKey.trim() || k.id === state.activeKeyId);
  const next = state.keyVault[(curIdx + 1) % state.keyVault.length];
  if (!next || next.key.trim() === failedKey.trim()) return null;
  state.activeKeyId = next.id;
  saveKeyVault();
  return next;
}

const el = (id) => document.getElementById(id);

function getCurrentLanguage() {
  return el("lang-select")?.value || "c";
}

function getCurrentFileName() {
  if (state.selectedTask && state.vplFileMap[state.selectedTask.cmid]) {
    return state.vplFileMap[state.selectedTask.cmid];
  }
  return DEFAULT_FILENAMES[getCurrentLanguage()] || "main.c";
}

function detectLanguage(courseName = "", fileName = "") {
  const fn = (fileName || "").toLowerCase();
  if (fn.endsWith(".py")) return "python";
  if (fn.endsWith(".cpp") || fn.endsWith(".cc") || fn.endsWith(".cxx")) return "cpp";
  if (fn.endsWith(".java")) return "java";
  if (fn.endsWith(".c")) return "c";

  const title = (courseName || "").toLowerCase();
  if (/\bpython\b/.test(title)) return "python";
  if (/\bc\+\+|cpp\b/.test(title)) return "cpp";
  if (/\bjava\b/.test(title)) return "java";
  return "c";
}

function updateEditorLanguageUi() {
  const lang = getCurrentLanguage();
  const mode = el("runner-mode").value;
  const isMoodle = mode === "vpl";
  el("editor-filename").textContent = getCurrentFileName();
  const labels = { c: "C", python: "Python", cpp: "C++", java: "Java" };
  const langName = labels[lang] || "Code";
  el("run-btn").textContent = `▶ Run ${langName} Code`;
  el("run-btn").classList.toggle("hidden", isMoodle);
  el("moodle-action-buttons").classList.toggle("hidden", !isMoodle);
}

async function apiFetch(url, options = {}) {
  const headers = {
    "Content-Type": "application/json",
    ...(options.headers || {}),
  };
  if (state.sessionId) headers["X-Session-Id"] = state.sessionId;
  const geminiKey = getActiveGeminiKey();
  if (geminiKey) headers["X-Gemini-Key"] = geminiKey;

  const resp = await fetch(url, { ...options, headers });
  if (resp.status === 401 && state.sessionId && state.sessionId !== "sample-preview" && !url.includes("/api/auth/")) {
    el("session-expired-banner")?.classList.remove("hidden");
  }
  const data = await resp.json().catch(() => ({}));
  if (!resp.ok) {
    throw new Error(data.error || `Request failed (${resp.status})`);
  }
  return data;
}

function setMobileSidebarOpen(open) {
  el("task-sidebar")?.classList.toggle("mobile-open", open);
  el("sidebar-backdrop")?.classList.toggle("hidden", !open);
}

function setMaxMaryOpen(open) {
  state.maxMaryOpen = open;
  el("workspace-view")?.classList.toggle("max-mary-mode", open);
  el("max-mary-drawer")?.classList.toggle("hidden", !open);
  el("sidebar-select-bar")?.classList.toggle("hidden", !open);
  el("max-mary-toggle-btn")?.classList.toggle("active-toggle", open);
  updateTickedCountUi(false);
  renderTaskTree();
}

function looksLikeFullProgram(text) {
  const trimmed = (text || "").trimStart();
  if (!trimmed) return false;
  return /^(?:#include\s*[<"]|#define\s+|using\s+namespace\b|import\s+\w+|from\s+\w+\s+import\b|public\s+class\b|def\s+main\b|int\s+main\s*\()/i.test(trimmed);
}

function isStarterOrBlankCode(code) {
  const norm = (code || "").replace(/\r\n/g, "\n").trim();
  if (!norm) return true;
  if (Object.values(STARTER_TEMPLATES).some((tpl) => tpl.replace(/\r\n/g, "\n").trim() === norm)) return true;
  if (LEGACY_PLACEHOLDERS.some((tpl) => tpl.replace(/\r\n/g, "\n").trim() === norm)) return true;
  return false;
}

function parseGradeScore(gradeText) {
  if (!gradeText) return null;
  const m = String(gradeText).match(/([0-9]+(?:\.[0-9]+)?)\s*\/\s*([0-9]+(?:\.[0-9]+)?)/);
  if (!m) return null;
  const score = parseFloat(m[1]);
  const max = parseFloat(m[2]);
  return max > 0 ? { score, max } : null;
}

function isTaskTenOnTen(task) {
  if (!task) return false;
  const parsed = parseGradeScore(state.gradeMap[task.cmid]);
  if (parsed) {
    return parsed.score >= parsed.max - 0.001;
  }
  return state.verifiedDoneMap[task.cmid] === true;
}

function init() {
  renderKeyVaultUi();
  if (el("auto-rotate-keys")) {
    el("auto-rotate-keys").checked = state.autoRotateKeys;
    el("auto-rotate-keys").addEventListener("change", () => {
      state.autoRotateKeys = el("auto-rotate-keys").checked;
      localStorage.setItem("moodle_auto_rotate_keys", String(state.autoRotateKeys));
    });
  }

  const savedTarget = localStorage.getItem("moodle_gemini_target");
  if (savedTarget && el("gemini-target")) el("gemini-target").value = savedTarget;
  syncAiTargetBadge();
  const savedMaxScope = localStorage.getItem("moodle_max_mary_scope");
  const validScopes = new Set(["unit", "ticked", "section", "overkill"]);
  if (el("max-mary-scope")) {
    el("max-mary-scope").value = validScopes.has(savedMaxScope) ? savedMaxScope : "unit";
  }

  // API Key Vault modal & selector
  const openVault = () => {
    el("key-vault-modal").classList.remove("hidden");
    el("new-key-value").focus();
  };
  el("manage-keys-btn").addEventListener("click", openVault);
  el("close-key-vault-btn").addEventListener("click", () => el("key-vault-modal").classList.add("hidden"));
  el("key-vault-modal").addEventListener("click", (e) => {
    if (e.target === el("key-vault-modal")) el("key-vault-modal").classList.add("hidden");
  });
  el("gemini-key-select").addEventListener("change", (e) => {
    if (e.target.value === "" || e.target.value === "__manage__") {
      openVault();
      renderKeyVaultUi();
      return;
    }
    state.activeKeyId = e.target.value;
    saveKeyVault();
  });
  el("toggle-new-key-vis").addEventListener("click", () => {
    const inp = el("new-key-value");
    inp.type = inp.type === "password" ? "text" : "password";
  });
  el("add-key-btn").addEventListener("click", () => {
    const rawKey = el("new-key-value").value.trim();
    if (!rawKey) {
      el("new-key-value").focus();
      return;
    }
    const existing = state.keyVault.find((k) => k.key.trim() === rawKey);
    if (existing) {
      state.activeKeyId = existing.id;
      saveKeyVault();
      el("new-key-value").value = "";
      el("new-key-label").value = "";
      return;
    }
    const rawLabel = el("new-key-label").value.trim();
    const label = rawLabel || `Key ${state.keyVault.length + 1}`;
    const entry = { id: `k_${Date.now()}`, label, key: rawKey };
    state.keyVault.push(entry);
    state.activeKeyId = entry.id;
    saveKeyVault();
    el("new-key-value").value = "";
    el("new-key-label").value = "";
  });

  // Session Reconnect Banner
  el("full-reauth-btn").addEventListener("click", () => {
    el("session-expired-banner").classList.add("hidden");
    el("workspace-view").classList.add("hidden");
    el("auth-view").classList.remove("hidden");
  });
  el("quick-reauth-btn").addEventListener("click", async () => {
    const rawCookie = el("quick-reauth-cookie").value.trim();
    if (!rawCookie) {
      el("quick-reauth-cookie").focus();
      return;
    }
    const btn = el("quick-reauth-btn");
    btn.disabled = true;
    btn.textContent = "Reconnecting...";
    try {
      const session = await apiFetch("/api/auth/login", {
        method: "POST",
        body: JSON.stringify({
          baseUrl: state.lastMoodleBaseUrl,
          moodleSessionCookie: rawCookie,
        }),
      });
      state.sessionId = session.sessionId;
      sessionStorage.setItem("moodle_session_id", session.sessionId);
      el("quick-reauth-cookie").value = "";
      el("session-expired-banner").classList.add("hidden");
      el("student-badge").textContent = session.displayName || "Student";
    } catch (err) {
      alert(`Reconnect failed: ${err.message}`);
    } finally {
      btn.disabled = false;
      btn.textContent = "Reconnect";
    }
  });

  el("gemini-target").addEventListener("change", () => {
    localStorage.setItem("moodle_gemini_target", el("gemini-target").value);
    syncAiTargetBadge();
  });
  el("max-mary-scope").addEventListener("change", () => {
    localStorage.setItem("moodle_max_mary_scope", el("max-mary-scope").value);
    updateTickedCountUi(false);
  });

  // Mobile sidebar drawer
  el("mobile-tasks-btn").addEventListener("click", () => setMobileSidebarOpen(true));
  el("mobile-sidebar-close").addEventListener("click", () => setMobileSidebarOpen(false));
  el("sidebar-backdrop").addEventListener("click", () => setMobileSidebarOpen(false));

  // Max Mary toggle drawer
  el("max-mary-toggle-btn").addEventListener("click", () => setMaxMaryOpen(!state.maxMaryOpen));
  el("close-max-mary-btn").addEventListener("click", () => setMaxMaryOpen(false));

  // Auth tabs & forms
  el("tab-creds").addEventListener("click", () => switchAuthTab("creds"));
  el("tab-cookie").addEventListener("click", () => switchAuthTab("cookie"));
  el("login-form").addEventListener("submit", handleLogin);
  el("preview-btn").addEventListener("click", handlePreviewSample);
  el("logout-btn").addEventListener("click", handleLogout);

  // Course select & filters
  el("course-select").addEventListener("change", (e) => loadCourse(e.target.value));
  el("task-search").addEventListener("input", (e) => {
    state.search = e.target.value.trim().toLowerCase();
    renderTaskTree();
  });

  document.querySelectorAll(".chip").forEach((chip) => {
    chip.addEventListener("click", () => {
      document.querySelectorAll(".chip").forEach((c) => c.classList.remove("active"));
      chip.classList.add("active");
      state.filter = chip.dataset.filter;
      renderTaskTree();
    });
  });

  // Editor ergonomics + Smart Paste
  const editor = el("code-editor");
  editor.value = STARTER_TEMPLATES.c;
  editor.addEventListener("keydown", (e) => {
    if (e.key === "Tab") {
      e.preventDefault();
      const start = editor.selectionStart;
      const end = editor.selectionEnd;
      editor.value = editor.value.substring(0, start) + "    " + editor.value.substring(end);
      editor.selectionStart = editor.selectionEnd = start + 4;
      scheduleSaveDraft();
    } else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === "s") {
      e.preventDefault();
      saveCurrentDraft();
      if (state.selectedTask && state.sessionId !== "sample-preview") {
        handleSaveVpl();
      }
    } else if ((e.ctrlKey || e.metaKey) && e.key === "Enter") {
      e.preventDefault();
      if (el("runner-mode").value === "vpl") {
        el("moodle-eval-btn").click();
      } else {
        handleRunClick();
      }
    }
  });

  editor.addEventListener("paste", (e) => {
    const pasted = e.clipboardData?.getData("text") || "";
    if (!pasted.trim()) return;

    if (looksLikeFullProgram(pasted) || isStarterOrBlankCode(editor.value)) {
      e.preventDefault();
      const cleaned = pasted.replace(/\r\n/g, "\n");
      editor.value = cleaned;
      editor.selectionStart = editor.selectionEnd = cleaned.length;
      saveCurrentDraft();
      el("editor-status").textContent = "📋 Replaced boilerplate with pasted code";
    }
  });

  editor.addEventListener("input", scheduleSaveDraft);

  el("lang-select").addEventListener("change", () => {
    const lang = getCurrentLanguage();
    if (isStarterOrBlankCode(el("code-editor").value)) {
      el("code-editor").value = STARTER_TEMPLATES[lang] || STARTER_TEMPLATES.c;
      saveCurrentDraft();
    }
    updateEditorLanguageUi();
  });

  el("runner-mode").addEventListener("change", updateEditorLanguageUi);
  el("starter-btn").addEventListener("click", () => {
    el("code-editor").value = STARTER_TEMPLATES[getCurrentLanguage()] || STARTER_TEMPLATES.c;
    saveCurrentDraft();
    el("editor-status").textContent = "Boilerplate reset";
  });

  el("copy-code-btn").addEventListener("click", () => copyText(el("code-editor").value, el("copy-code-btn")));
  el("copy-gemini-btn").addEventListener("click", () => copyText(state.lastGeminiCode, el("copy-gemini-btn")));
  el("apply-gemini-btn").addEventListener("click", () => {
    if (!state.lastGeminiCode) return;
    el("code-editor").value = state.lastGeminiCode;
    saveCurrentDraft();
    el("editor-status").textContent = "Applied Gemini fix";
  });

  el("toggle-done-btn").addEventListener("click", toggleSelectedDone);
  el("load-vpl-btn").addEventListener("click", handleLoadVpl);
  el("save-vpl-btn").addEventListener("click", handleSaveVpl);
  el("run-btn").addEventListener("click", handleRunClick);
  el("moodle-save-action-btn").addEventListener("click", handleSaveVpl);
  el("moodle-run-btn").addEventListener("click", () => handleMoodleAction("vpl", el("moodle-run-btn"), "▶ Run VPL"));
  el("moodle-eval-btn").addEventListener("click", () => handleMoodleAction("vpl-evaluate", el("moodle-eval-btn"), "✅ Evaluate in Moodle (Get Points)"));

  el("toggle-verbose-btn").addEventListener("click", () => {
    const wrap = el("verbose-wrap");
    const isHidden = wrap.classList.toggle("hidden");
    el("toggle-verbose-btn").classList.toggle("active-verbose", !isHidden);
    el("toggle-verbose-btn").textContent = isHidden
      ? "🔍 Raw Log ▾"
      : "🔍 Hide Raw Log ▴";
    if (!isHidden) {
      el("console-raw")?.classList.remove("hidden");
      switchOutputTab("console");
      wrap.scrollIntoView({ behavior: "smooth", block: "nearest" });
    }
  });
  el("copy-raw-btn")?.addEventListener("click", () => {
    copyText(el("console-raw-tab")?.textContent || "", el("copy-raw-btn"));
  });

  el("gemini-fix-btn").addEventListener("click", handleGeminiFix);
  el("hail-mary-btn").addEventListener("click", handleHailMary);
  el("max-mary-btn").addEventListener("click", handleMaxMary);
  el("stop-hail-btn").addEventListener("click", () => {
    if (state.hailAbort) state.hailAbort.abort();
  });
  el("stop-max-mary-btn").addEventListener("click", () => {
    if (state.hailAbort) state.hailAbort.abort();
  });

  el("tick-pending-btn").addEventListener("click", () => {
    getFilteredCourseTasks().forEach((t) => {
      if (!isTaskTenOnTen(t)) state.tickedMap[t.cmid] = true;
    });
    persistTickedMap(true);
    renderTaskTree();
  });

  el("clear-ticks-btn").addEventListener("click", () => {
    state.tickedMap = {};
    persistTickedMap(true);
    renderTaskTree();
  });

  // Export .docx menu popover
  const exportBtn = el("export-menu-btn");
  const exportMenu = el("export-dropdown");
  exportBtn.addEventListener("click", (e) => {
    e.stopPropagation();
    const isHidden = exportMenu.classList.toggle("hidden");
    exportBtn.setAttribute("aria-expanded", String(!isHidden));
  });
  document.addEventListener("click", (e) => {
    if (!exportMenu.classList.contains("hidden") && !el("export-menu-wrap").contains(e.target)) {
      exportMenu.classList.add("hidden");
      exportBtn.setAttribute("aria-expanded", "false");
    }
  });

  const closeExportAndRun = (mode, srcBtn) => {
    exportMenu.classList.add("hidden");
    exportBtn.setAttribute("aria-expanded", "false");
    exportDocx(mode, exportBtn, srcBtn);
  };
  el("export-task-docx-btn").addEventListener("click", () => closeExportAndRun("current", el("export-task-docx-btn")));
  el("export-unit-docx-btn").addEventListener("click", () => closeExportAndRun("unit", el("export-unit-docx-btn")));
  el("export-ticked-docx-btn").addEventListener("click", () => closeExportAndRun("ticked", el("export-ticked-docx-btn")));
  el("export-quizzes-docx-btn").addEventListener("click", () => closeExportAndRun("quizzes", el("export-quizzes-docx-btn")));
  el("export-all-docx-btn").addEventListener("click", () => closeExportAndRun("all", el("export-all-docx-btn")));

  el("quiz-refresh-btn").addEventListener("click", () => {
    if (state.selectedTask?.modType === "quiz") loadSelectedQuiz(state.selectedTask.cmid, false);
  });
  el("quiz-start-btn").addEventListener("click", () => {
    if (state.selectedTask?.modType === "quiz") loadSelectedQuiz(state.selectedTask.cmid, true);
  });
  el("quiz-ask-all-btn").addEventListener("click", askGeminiAllQuizQuestions);

  document.querySelectorAll("[data-out-tab]").forEach((btn) => {
    btn.addEventListener("click", () => switchOutputTab(btn.dataset.outTab));
  });

  updateEditorLanguageUi();
  updateTickedCountUi(false);
  updateApiCallsUi();
  checkHealth();
}

async function checkHealth() {
  try {
    const res = await fetch("/api/health").then((r) => r.json());
    const pill = el("runner-health-pill");
    const tools = res.localTools || {};
    const installed = Object.entries(tools).filter(([, v]) => !!v).map(([, v]) => v);
    pill.textContent = installed.length > 0
      ? `Runner: Local (${installed.join(", ")}) + Cloud`
      : "Runner: Cloud (C / Py / C++ / Java)";
  } catch {
    el("runner-health-pill").textContent = "Runner offline";
  }
}

function switchAuthTab(mode) {
  state.authMode = mode;
  el("tab-creds").classList.toggle("active", mode === "creds");
  el("tab-cookie").classList.toggle("active", mode === "cookie");
  el("panel-creds").classList.toggle("hidden", mode !== "creds");
  el("panel-cookie").classList.toggle("hidden", mode !== "cookie");
  el("auth-error").classList.add("hidden");
}

function showAuthError(msg) {
  const box = el("auth-error");
  box.textContent = msg;
  box.classList.remove("hidden");
}

async function handleLogin(e) {
  e.preventDefault();
  el("auth-error").classList.add("hidden");
  const btn = el("login-btn");
  btn.disabled = true;
  btn.textContent = "Connecting to Moodle...";

  try {
    const baseUrl = el("moodle-url").value.trim();
    const payload = state.authMode === "cookie"
      ? { baseUrl, moodleSessionCookie: el("moodle-cookie").value.trim() }
      : { baseUrl, username: el("username").value.trim(), password: el("password").value };

    const session = await apiFetch("/api/auth/login", {
      method: "POST",
      body: JSON.stringify(payload),
    });

    enterWorkspace(session);
  } catch (err) {
    showAuthError(err.message);
  } finally {
    btn.disabled = false;
    btn.textContent = "Connect to Moodle";
  }
}

async function handlePreviewSample() {
  el("auth-error").classList.add("hidden");
  try {
    const session = await apiFetch("/api/sample-session");
    enterWorkspace(session);
  } catch (err) {
    showAuthError(err.message);
  }
}

function enterWorkspace(session) {
  state.sessionId = session.sessionId;
  sessionStorage.setItem("moodle_session_id", session.sessionId);
  if (session.baseUrl) {
    state.lastMoodleBaseUrl = session.baseUrl;
    localStorage.setItem("moodle_last_base_url", session.baseUrl);
  }
  el("session-expired-banner")?.classList.add("hidden");
  startKeepAliveTimer();
  const rawCourses = session.courses || [];
  const seenCourseIds = new Set();
  const deduped = [];
  for (const c of rawCourses) {
    const cid = String(c.id || "").trim();
    if (!cid || seenCourseIds.has(cid)) continue;
    seenCourseIds.add(cid);
    deduped.push(c);
  }
  state.courses = deduped.length > 1
    ? deduped.filter((c) => String(c.id) !== "1" && !/site\s+home/i.test(c.name || ""))
    : deduped;

  el("student-badge").textContent = session.displayName || "Student";
  const select = el("course-select");
  select.innerHTML = "";
  state.courses.forEach((c) => {
    const opt = document.createElement("option");
    opt.value = c.id;
    opt.textContent = c.name;
    select.appendChild(opt);
  });

  el("auth-view").classList.add("hidden");
  el("workspace-view").classList.remove("hidden");

  if (state.courses.length > 0) {
    const preferred = state.courses.find((c) => /pps|csds|lab|python|programming/i.test(c.name)) || state.courses[0];
    select.value = preferred.id;
    loadCourse(preferred.id);
  } else {
    renderNoCoursesPrompt();
  }
}

function renderNoCoursesPrompt() {
  el("task-tree").innerHTML = `
    <div style="padding:12px; display:flex; flex-direction:column; gap:8px;">
      <div class="muted">No enrolled courses were auto-detected. Enter your Moodle Course ID (e.g. <code>249</code> from <code>course/view.php?id=249</code>):</div>
      <input id="manual-course-id" type="text" value="249" placeholder="Course ID (e.g. 249)" />
      <button id="manual-course-btn" class="btn primary small" type="button">Load Course</button>
    </div>
  `;
  el("manual-course-btn").addEventListener("click", () => {
    const cid = el("manual-course-id").value.trim();
    if (!cid) return;
    const opt = document.createElement("option");
    opt.value = cid;
    opt.textContent = `Course ${cid}`;
    el("course-select").appendChild(opt);
    el("course-select").value = cid;
    loadCourse(cid);
  });
}

function startKeepAliveTimer() {
  if (state.keepAliveTimer) clearInterval(state.keepAliveTimer);
  if (!state.sessionId || state.sessionId === "sample-preview") return;
  state.keepAliveTimer = setInterval(async () => {
    try {
      const resp = await fetch("/api/auth/keepalive", {
        method: "POST",
        headers: { "X-Session-Id": state.sessionId },
      });
      if (resp.status === 401) {
        el("session-expired-banner")?.classList.remove("hidden");
      }
    } catch {}
  }, 15 * 60 * 1000);
}

async function handleLogout() {
  if (state.keepAliveTimer) {
    clearInterval(state.keepAliveTimer);
    state.keepAliveTimer = null;
  }
  try {
    await apiFetch("/api/auth/logout", { method: "POST" });
  } catch {}
  state.sessionId = "";
  sessionStorage.removeItem("moodle_session_id");
  el("workspace-view").classList.add("hidden");
  el("auth-view").classList.remove("hidden");
}

async function loadCourse(courseId) {
  el("task-tree").innerHTML = `<div class="muted" style="padding:12px">Loading course tasks...</div>`;
  try {
    const detail = await apiFetch(`/api/courses/${encodeURIComponent(courseId)}`);
    state.courseDetail = detail;

    const courseLang = detectLanguage(detail.courseTitle || "");
    el("lang-select").value = courseLang;
    updateEditorLanguageUi();

    renderTaskTree();

    const firstProgram = getAllCourseTasks()[0];
    if (firstProgram) {
      selectTask(firstProgram);
    }

    if (state.sessionId && state.sessionId !== "sample-preview") {
      loadCourseGrades(courseId);
    }
  } catch (err) {
    el("task-tree").innerHTML = `<div class="alert error">${escapeHtml(err.message)}</div>`;
  }
}

async function loadCourseGrades(courseId) {
  try {
    const res = await apiFetch(`/api/courses/${encodeURIComponent(courseId)}/grades`);
    const grades = res.grades || [];
    if (grades.length === 0) return;

    grades.forEach((g) => {
      if (g.gradeText) {
        state.gradeMap[g.cmid] = g.gradeText;
      }
      if (g.isDone) {
        state.verifiedDoneMap[g.cmid] = true;
      } else {
        delete state.verifiedDoneMap[g.cmid];
      }
    });

    localStorage.setItem("moodle_grade_map", JSON.stringify(state.gradeMap));
    localStorage.setItem("moodle_verified_done_map", JSON.stringify(state.verifiedDoneMap));
    renderTaskTree();
    if (state.selectedTask) {
      updateSelectedGradeUi(state.selectedTask.cmid);
    }
  } catch {
    // Grades page optional
  }
}

function getAllCourseTasks() {
  const detail = state.courseDetail;
  if (!detail) return [];
  const allActivities = (detail.sections || []).flatMap((sec) => sec.activities || []);
  const codingAndQuizzes = allActivities.filter((act) => act.modType === "vpl" || act.modType === "quiz");
  return codingAndQuizzes.length > 0
    ? codingAndQuizzes
    : allActivities.filter((act) => act.modType !== "forum" && act.modType !== "label" && act.modType !== "subsection");
}

function getFilteredCourseTasks() {
  return getAllCourseTasks().filter((act) => {
    const isTaskLabel = /^TASK\s+\d+/i.test(act.taskGroup || "");
    if (state.filter === "quizzes" && act.modType !== "quiz") return false;
    if (state.filter === "tasks" && (act.modType === "quiz" || !isTaskLabel)) return false;
    if (state.filter === "extra" && (act.modType === "quiz" || isTaskLabel)) return false;
    if (state.filter === "done" && !isTaskTenOnTen(act) && !state.bookmarkMap[act.cmid]) return false;
    if (state.search) {
      const hay = `${act.name} ${act.taskGroup} ${act.sectionTitle} ${act.descriptionText}`.toLowerCase();
      if (!hay.includes(state.search)) return false;
    }
    return true;
  });
}

function persistTickedMap(autoSwitchScope = false) {
  localStorage.setItem("moodle_ticked_map", JSON.stringify(state.tickedMap));
  updateTickedCountUi(autoSwitchScope);
}

function updateTickedCountUi(autoSwitchScope = false) {
  const allTasks = getAllCourseTasks();
  const validCmids = new Set(allTasks.map((t) => t.cmid));
  const count = allTasks.length > 0
    ? Object.keys(state.tickedMap).filter((k) => state.tickedMap[k] && validCmids.has(k)).length
    : Object.keys(state.tickedMap).filter((k) => state.tickedMap[k]).length;

  const pill = el("ticked-count-pill");
  if (pill) {
    pill.textContent = count > 0
      ? `${count} ticked — ready to run Max Mary or export`
      : "0 ticked — tick units/programs on the left or run Overkill";
  }

  const opt = el("max-mary-ticked-opt");
  if (opt) opt.textContent = `Ticked Units / Programs (${count})`;

  const scopeSel = el("max-mary-scope");
  if (autoSwitchScope && scopeSel) {
    if (count > 0 && scopeSel.value !== "ticked") {
      scopeSel.value = "ticked";
      localStorage.setItem("moodle_max_mary_scope", "ticked");
    } else if (count === 0 && scopeSel.value === "ticked") {
      scopeSel.value = "unit";
      localStorage.setItem("moodle_max_mary_scope", "unit");
    }
  }

  if (!state.hailRunning && el("max-mary-btn")) {
    el("max-mary-btn").textContent = count > 0 && scopeSel?.value === "ticked"
      ? `▶ Start Max Mary (${count})`
      : "▶ Start Max Mary";
  }
}

function renderTaskTree() {
  const container = el("task-tree");
  const detail = state.courseDetail;
  if (!detail) return;

  const sourceList = getFilteredCourseTasks();
  const grouped = new Map();
  sourceList.forEach((act) => {
    const key = act.taskGroup || act.sectionTitle || "Programs";
    if (!grouped.has(key)) grouped.set(key, []);
    grouped.get(key).push(act);
  });

  if (grouped.size === 0) {
    const allTasks = getAllCourseTasks();
    const reason = allTasks.length === 0
      ? "0 VPL coding labs parsed from this course."
      : `No tasks match your current filter/search (${allTasks.length} VPL labs in course).`;
    container.innerHTML = `<div class="muted" style="padding:12px">${escapeHtml(reason)}</div>`;
    updateTickedCountUi(false);
    return;
  }

  container.innerHTML = "";
  grouped.forEach((items, groupName) => {
    const gDiv = document.createElement("div");
    gDiv.className = "task-group";

    // Unit header is strictly a collection container (never a runnable task)
    const title = document.createElement("label");
    title.className = "task-group-title";
    const groupCb = document.createElement("input");
    groupCb.type = "checkbox";
    groupCb.className = "select-cb unit-select-cb";
    groupCb.title = `Tick all ${items.length} tasks inside ${groupName}`;
    const tickedInGroup = items.filter((item) => !!state.tickedMap[item.cmid]).length;
    groupCb.checked = tickedInGroup === items.length && items.length > 0;
    groupCb.indeterminate = tickedInGroup > 0 && tickedInGroup < items.length;
    groupCb.addEventListener("change", () => {
      items.forEach((item) => {
        if (groupCb.checked) state.tickedMap[item.cmid] = true;
        else delete state.tickedMap[item.cmid];
      });
      persistTickedMap(true);
      renderTaskTree();
    });

    const doneInGroup = items.filter((it) => isTaskTenOnTen(it)).length;
    const titleText = document.createElement("span");
    titleText.textContent = groupName;
    const countTag = document.createElement("span");
    countTag.className = "unit-count-tag";
    countTag.textContent = `${doneInGroup}/${items.length}`;

    title.appendChild(groupCb);
    title.appendChild(titleText);
    title.appendChild(countTag);
    gDiv.appendChild(title);

    items.forEach((item) => {
      const row = document.createElement("div");
      row.className = "task-row" + (state.selectedTask?.cmid === item.cmid ? " active-row" : "");

      const cb = document.createElement("input");
      cb.type = "checkbox";
      cb.className = "select-cb task-select-cb";
      cb.checked = !!state.tickedMap[item.cmid];
      cb.title = `Select ${item.name} for Max Mary / Export`;
      cb.addEventListener("change", (e) => {
        e.stopPropagation();
        if (cb.checked) state.tickedMap[item.cmid] = true;
        else delete state.tickedMap[item.cmid];
        persistTickedMap(true);
        const nowTicked = items.filter((it) => !!state.tickedMap[it.cmid]).length;
        groupCb.checked = nowTicked === items.length;
        groupCb.indeterminate = nowTicked > 0 && nowTicked < items.length;
      });

      const btn = document.createElement("button");
      btn.type = "button";
      btn.className = "task-item";
      const verifiedFull = isTaskTenOnTen(item);
      const bookmarked = !!state.bookmarkMap[item.cmid];
      const gradeText = state.gradeMap[item.cmid];
      const parsedGrade = parseGradeScore(gradeText);
      const isPartialGrade = parsedGrade && parsedGrade.score < parsedGrade.max - 0.001;
      const previewLine = (item.descriptionText || "").split("\n")[0] || item.sectionTitle;

      btn.innerHTML = `
        <div>
          <div style="font-weight:600">${escapeHtml(item.name)}</div>
          <div class="task-item-sub">${escapeHtml(previewLine)}</div>
        </div>
        <div class="task-badges">
          ${item.modType === "quiz" ? '<span class="pill quiz" style="font-size:10px;padding:1px 6px">QUIZ</span>' : ""}
          ${gradeText ? `<span class="task-grade${isPartialGrade ? " partial" : ""}">${escapeHtml(gradeText)}</span>` : ""}
          ${(verifiedFull || bookmarked) ? '<span class="done-dot">✓</span>' : ""}
        </div>
      `;
      btn.addEventListener("click", () => {
        selectTask(item);
        if (window.innerWidth <= 900) {
          setMobileSidebarOpen(false);
        }
      });

      row.appendChild(cb);
      row.appendChild(btn);
      gDiv.appendChild(row);
    });
    container.appendChild(gDiv);
  });

  const activeRow = container.querySelector(".active-row");
  if (activeRow && state.hailRunning) {
    activeRow.scrollIntoView({ behavior: "smooth", block: "nearest" });
  }

  updateTickedCountUi(false);
}

function updateSelectedGradeUi(cmid) {
  const grade = state.gradeMap[cmid];
  const gradeEl = el("prob-grade");
  if (grade) {
    gradeEl.textContent = `Grade: ${grade}`;
    gradeEl.classList.remove("hidden");
  } else {
    gradeEl.classList.add("hidden");
  }
  const done = isTaskTenOnTen({ cmid }) || !!state.bookmarkMap[cmid];
  el("toggle-done-btn").textContent = done ? "✓ Done" : "Mark Done";
}

function selectTask(task, fetchDetails = true) {
  state.selectedTask = task;
  state.lastRunError = "";
  el("console-score-pill").classList.add("hidden");
  el("console-score-bar-wrap").classList.add("hidden");
  el("console-diffs").classList.add("hidden");
  el("console-diffs").innerHTML = "";
  el("verbose-wrap").classList.add("hidden");
  el("toggle-verbose-btn").classList.remove("active-verbose");
  el("toggle-verbose-btn").textContent = "🔍 Raw Log ▾";

  const isQuiz = task.modType === "quiz";
  el("prob-group").textContent = isQuiz ? "QUIZ" : (task.taskGroup || "PROGRAM");
  el("prob-section").textContent = task.sectionTitle || "Course";
  el("prob-title").textContent = task.name;
  el("prob-desc").textContent = task.descriptionText || (isQuiz ? "Loading quiz details..." : "Loading question details...");
  el("open-legacy-link").href = task.url || "#";

  setWorkspaceMode(isQuiz ? "quiz" : "vpl");

  if (task.dueDate) {
    el("prob-due").textContent = `Due: ${task.dueDate}`;
    el("prob-due").classList.remove("hidden");
  } else {
    el("prob-due").classList.add("hidden");
  }

  if (isQuiz) {
    updateSelectedGradeUi(task.cmid);
    renderTaskTree();
    if (fetchDetails && task.cmid && state.sessionId && state.sessionId !== "sample-preview") {
      loadSelectedQuiz(task.cmid, false).catch(() => {});
    } else {
      renderQuizWorkspace(state.quizCache[task.cmid] || null);
    }
    return;
  }

  const vplName = state.vplFileMap[task.cmid];
  const courseTitle = state.courseDetail?.courseTitle || "";
  const inferredLang = detectLanguage(courseTitle, vplName || "");
  el("lang-select").value = inferredLang;

  updateSelectedGradeUi(task.cmid);
  updateEditorLanguageUi();

  const savedDraft = state.draftMap[task.cmid];
  el("code-editor").value = savedDraft !== undefined
    ? savedDraft
    : (STARTER_TEMPLATES[inferredLang] || STARTER_TEMPLATES.c);
  el("editor-status").textContent = savedDraft ? "Restored local draft" : "Boilerplate ready · Ctrl+V replaces";
  renderTaskTree();

  if (fetchDetails && task.cmid && state.sessionId && state.sessionId !== "sample-preview") {
    ensureSelectedTaskDetailsLoaded(task.cmid).catch(() => {});
  } else if (!task.descriptionText) {
    el("prob-desc").textContent = "No description provided on course page.";
  }
}

async function ensureSelectedTaskDetailsLoaded(cmid) {
  if (!cmid || !state.sessionId || state.sessionId === "sample-preview") return null;
  try {
    const res = await apiFetch(`/api/vpl/${encodeURIComponent(cmid)}`);
    const targetTask = getAllCourseTasks().find((a) => a.cmid === cmid)
      || (state.selectedTask?.cmid === cmid ? state.selectedTask : null);

    if (res.descriptionText && targetTask && !targetTask.descriptionText) {
      targetTask.descriptionText = res.descriptionText;
    }

    if (state.selectedTask?.cmid === cmid) {
      if (res.descriptionText && !state.selectedTask.descriptionText) {
        state.selectedTask.descriptionText = res.descriptionText;
      }
      el("prob-desc").textContent = state.selectedTask.descriptionText || "No description provided on course/VPL page.";
    }

    if (res.fileName) {
      state.vplFileMap[cmid] = res.fileName;
      localStorage.setItem("moodle_vpl_file_map", JSON.stringify(state.vplFileMap));
      if (state.selectedTask?.cmid === cmid) {
        const lang = detectLanguage(state.courseDetail?.courseTitle || "", res.fileName);
        el("lang-select").value = lang;
        updateEditorLanguageUi();
      }
    }
    if (res.gradeText) {
      state.gradeMap[cmid] = res.gradeText;
      localStorage.setItem("moodle_grade_map", JSON.stringify(state.gradeMap));
    }
    if (res.isDone) {
      state.verifiedDoneMap[cmid] = true;
    } else if (res.gradeText) {
      delete state.verifiedDoneMap[cmid];
    }
    localStorage.setItem("moodle_verified_done_map", JSON.stringify(state.verifiedDoneMap));

    if (state.selectedTask?.cmid === cmid) {
      updateSelectedGradeUi(cmid);
      if (res.rawResponse) {
        setConsoleRawLog(res.rawResponse);
      }
    }
    renderTaskTree();
    return res;
  } catch {
    if (state.selectedTask?.cmid === cmid && !state.selectedTask.descriptionText) {
      el("prob-desc").textContent = "No description provided on course page.";
    }
    return null;
  }
}

function scheduleSaveDraft() {
  if (!state.selectedTask) return;
  if (state.draftSaveTimer) clearTimeout(state.draftSaveTimer);
  el("editor-status").textContent = "Editing...";
  state.draftSaveTimer = setTimeout(() => {
    state.draftSaveTimer = null;
    saveCurrentDraft();
  }, 220);
}

function saveCurrentDraft() {
  if (state.draftSaveTimer) {
    clearTimeout(state.draftSaveTimer);
    state.draftSaveTimer = null;
  }
  if (!state.selectedTask) return;
  state.draftMap[state.selectedTask.cmid] = el("code-editor").value;
  localStorage.setItem("moodle_draft_map", JSON.stringify(state.draftMap));
  el("editor-status").textContent = "Saved locally";
}

function toggleSelectedDone() {
  if (!state.selectedTask) return;
  const cmid = state.selectedTask.cmid;
  state.bookmarkMap[cmid] = !state.bookmarkMap[cmid];
  localStorage.setItem("moodle_done_map", JSON.stringify(state.bookmarkMap));
  updateSelectedGradeUi(cmid);
  renderTaskTree();
}

async function handleLoadVpl() {
  if (!state.selectedTask) return;
  const cmid = state.selectedTask.cmid;
  const btn = el("load-vpl-btn");
  btn.disabled = true;
  btn.textContent = "Loading...";
  try {
    const res = await ensureSelectedTaskDetailsLoaded(cmid);
    if (!res) throw new Error("Sign in with a live Moodle session first.");

    if (res.existingCode) {
      el("code-editor").value = res.existingCode;
      saveCurrentDraft();
    }
    switchOutputTab("console");
    el("console-meta").textContent = res.statusMessage || "Checked VPL activity.";
    el("console-output").textContent = res.existingCode
      ? `Loaded '${res.fileName || "code"}' from Moodle VPL into editor.`
      : (res.statusMessage || "");
  } catch (err) {
    switchOutputTab("console");
    el("console-meta").textContent = "VPL check failed";
    el("console-output").textContent = err.message;
  } finally {
    btn.disabled = false;
    btn.textContent = "Load VPL";
  }
}

async function handleSaveVpl() {
  if (!state.selectedTask) return;
  const cmid = state.selectedTask.cmid;
  const btn = el("save-vpl-btn");
  const idleText = btn.textContent;
  btn.disabled = true;
  btn.textContent = "Saving...";
  switchOutputTab("console");
  el("console-meta").textContent = "Saving code to Moodle VPL...";
  el("console-output").textContent = "";

  try {
    const res = await apiFetch("/api/vpl/save", {
      method: "POST",
      body: JSON.stringify({
        cmid,
        code: el("code-editor").value,
        fileName: getCurrentFileName(),
        action: "save",
      }),
    });

    if (res.fileName) {
      state.vplFileMap[cmid] = res.fileName;
      localStorage.setItem("moodle_vpl_file_map", JSON.stringify(state.vplFileMap));
      updateEditorLanguageUi();
    }

    setConsoleRawLog(res.rawResponse || "");
    el("console-meta").textContent = `💾 Saved · File: ${res.fileName}`;
    el("console-output").textContent = res.message || `Saved to Moodle VPL as '${res.fileName}'.`;
    el("editor-status").textContent = `Saved to VPL (${res.fileName})`;
  } catch (err) {
    el("console-meta").textContent = "❌ VPL Save failed";
    el("console-output").textContent = err.message;
  } finally {
    btn.disabled = false;
    btn.textContent = idleText;
  }
}

async function runCurrentCode(overrideMode = null) {
  const code = el("code-editor").value;
  const stdin = el("stdin-input").value;
  const mode = overrideMode || el("runner-mode").value;
  const cmid = state.selectedTask?.cmid || null;
  const language = getCurrentLanguage();
  const fileName = getCurrentFileName();

  return await apiFetch("/api/run", {
    method: "POST",
    body: JSON.stringify({ code, stdin, mode, cmid, language, fileName }),
  });
}

async function handleRunClick() {
  const btn = el("run-btn");
  btn.disabled = true;
  btn.textContent = "Running...";
  switchOutputTab("console");
  el("console-meta").textContent = "Compiling & running...";
  el("console-score-pill").classList.add("hidden");
  el("console-score-bar-wrap").classList.add("hidden");
  el("console-diffs").classList.add("hidden");
  el("verbose-wrap").classList.add("hidden");
  el("console-output").textContent = "";

  try {
    const res = await runCurrentCode("local");
    renderConsoleResult(res);
  } catch (err) {
    state.lastRunError = err.message;
    el("console-meta").textContent = "Execution failed";
    el("console-output").textContent = err.message;
  } finally {
    btn.disabled = false;
    updateEditorLanguageUi();
  }
}

async function handleMoodleAction(vplMode, btn, idleLabel) {
  if (!state.selectedTask) {
    alert("Select a Moodle VPL task first.");
    return;
  }

  btn.disabled = true;
  btn.textContent = vplMode === "vpl-evaluate" ? "Evaluating on Moodle..." : "Running on Moodle...";
  switchOutputTab("console");
  el("console-meta").textContent = vplMode === "vpl-evaluate"
    ? "Saving & evaluating against Moodle test cases..."
    : "Saving & executing in Moodle VPL...";
  el("console-score-pill").classList.add("hidden");
  el("console-score-bar-wrap").classList.add("hidden");
  el("console-diffs").classList.add("hidden");
  el("verbose-wrap").classList.add("hidden");
  el("console-output").textContent = "";

  try {
    const res = await runCurrentCode(vplMode);
    renderConsoleResult(res);
    if (vplMode === "vpl-evaluate" && state.courseDetail?.courseId) {
      setTimeout(() => loadCourseGrades(state.courseDetail.courseId), 1500);
    }
  } catch (err) {
    state.lastRunError = err.message;
    el("console-meta").textContent = "Moodle VPL execution failed";
    el("console-output").textContent = err.message;
  } finally {
    btn.disabled = false;
    btn.textContent = idleLabel;
  }
}

function parseVplTestCases(text) {
  if (!text) return [];
  const norm = String(text).replace(/\r\n/g, "\n");
  const blocks = [];
  const regex = /(Test\s+\d+[^\n]*)\n([\s\S]*?)(?=(?:\nTest\s+\d+|\nSummary of tests|$))/gi;
  let match;
  while ((match = regex.exec(norm)) !== null) {
    const body = match[2] || "";
    if (!/---\s*(?:Input|Program output|Expected output)/i.test(body)) continue;
    const inp = body.match(/---\s*Input\s*---\s*\n?([\s\S]*?)(?=\n?---|$)/i)?.[1]?.trim() ?? "";
    const got = body.match(/---\s*Program output\s*---\s*\n?([\s\S]*?)(?=\n?---|$)/i)?.[1]?.trim() ?? "";
    const exp = body.match(/---\s*Expected output[^-\n]*---\s*\n?([\s\S]*?)$/i)?.[1]?.trim() ?? "";
    if (got || exp) {
      blocks.push({ title: match[1].trim(), input: inp, actual: got, expected: exp });
    }
  }
  return blocks;
}

function renderDiffCardsInto(container, cases) {
  container.innerHTML = "";
  cases.forEach((tc) => {
    const card = document.createElement("div");
    card.className = "diff-card";
    card.innerHTML = `
      <div class="diff-card-title"><span>${escapeHtml(tc.title)}</span><span>Mismatch</span></div>
      ${tc.input ? `<div class="diff-label">Input</div><pre class="diff-box">${escapeHtml(tc.input)}</pre>` : ""}
      <div class="diff-label">Your Output</div><pre class="diff-box actual">${escapeHtml(tc.actual || "(empty)")}</pre>
      <div class="diff-label">Expected Output</div><pre class="diff-box expected">${escapeHtml(tc.expected || "(empty)")}</pre>
    `;
    container.appendChild(card);
  });
}

function renderConsoleResult(res) {
  const isVplEval = res.stage === "vpl-evaluate" || !!res.gradeText;
  const statusIcon = res.success
    ? "✅ PASSED"
    : (isVplEval && res.score != null && res.score > 0 ? "⚠️ PARTIAL / FAILED TESTS" : "❌ ERROR");
  el("console-meta").textContent = `${statusIcon} · Stage: ${res.stage} · ${res.provider} · ${res.durationMs}ms`;

  state.lastRunError = res.success ? "" : (res.combinedError || res.stderr || "");

  // Prominent Score Pill + Visual Progress Bar
  const scorePill = el("console-score-pill");
  const barWrap = el("console-score-bar-wrap");
  const barFill = el("console-score-bar");

  if (res.gradeText) {
    scorePill.textContent = `Points: ${res.gradeText}`;
    scorePill.classList.remove("hidden", "done", "warn", "fail");
    const pct = res.score != null && res.maxScore > 0 ? Math.max(0, Math.min(100, (res.score / res.maxScore) * 100)) : 0;
    barWrap.classList.remove("hidden");
    barFill.classList.remove("warn", "fail");
    barFill.style.width = `${pct}%`;

    const passedFull = res.success || (res.score != null && res.maxScore > 0 && res.score >= res.maxScore - 0.001);
    if (passedFull) {
      scorePill.classList.add("done");
    } else if (res.score != null && res.score > 0) {
      scorePill.classList.add("warn");
      barFill.classList.add("warn");
    } else {
      scorePill.classList.add("fail");
      barFill.classList.add("fail");
    }

    if (state.selectedTask?.cmid) {
      const cmid = state.selectedTask.cmid;
      state.gradeMap[cmid] = res.gradeText;
      localStorage.setItem("moodle_grade_map", JSON.stringify(state.gradeMap));
      if (passedFull) {
        state.verifiedDoneMap[cmid] = true;
      } else {
        delete state.verifiedDoneMap[cmid];
      }
      localStorage.setItem("moodle_verified_done_map", JSON.stringify(state.verifiedDoneMap));
      updateSelectedGradeUi(cmid);
      renderTaskTree();
    }
  } else {
    scorePill.classList.add("hidden");
    barWrap.classList.add("hidden");
  }

  // Visual Test Case Diff Cards
  const diffsEl = el("console-diffs");
  const parsedCases = parseVplTestCases(res.combinedError || res.stdout || "");
  if (parsedCases.length > 0) {
    renderDiffCardsInto(diffsEl, parsedCases);
    diffsEl.classList.remove("hidden");
  } else {
    diffsEl.classList.add("hidden");
    diffsEl.innerHTML = "";
  }

  const parts = [];
  if (res.stdout) parts.push(`--- OUTPUT ---\n${res.stdout}`);
  if (res.combinedError) {
    const errHeader = isVplEval ? "--- DETAILS ---" : "--- COMPILER / STDERR ---";
    parts.push(`${errHeader}\n${res.combinedError}`);
  }
  if (parts.length === 0) parts.push("(Program exited with no output)");
  el("console-output").textContent = parts.join("\n\n");

  setConsoleRawLog(res.rawResponse || "");
}

function setConsoleRawLog(rawText) {
  const verboseWrap = el("verbose-wrap");
  const verboseBtn = el("toggle-verbose-btn");
  const rawPre = el("console-raw");
  const rawTabPre = el("console-raw-tab");
  const rawDot = el("raw-ready-dot");
  const copyRawBtn = el("copy-raw-btn");
  const emptyMsg = "No raw Moodle server response captured yet. Run, Save, or Evaluate on Moodle VPL to inspect it here.";
  if (rawPre) {
    rawPre.classList.remove("hidden");
    rawPre.textContent = rawText || emptyMsg;
  }
  if (rawTabPre) rawTabPre.textContent = rawText || emptyMsg;
  if (rawDot) rawDot.classList.toggle("hidden", !rawText);
  if (copyRawBtn) copyRawBtn.disabled = !rawText;
  if (verboseBtn) {
    verboseBtn.classList.remove("hidden", "active-verbose");
    verboseBtn.textContent = rawText ? "🔍 Raw Log (Ready) ▾" : "🔍 Raw Log ▾";
  }
  if (verboseWrap) verboseWrap.classList.add("hidden");
}

function syncAiTargetBadge() {
  const mode = el("gemini-target")?.value || "tab";
  const badge = el("ai-target-badge");
  if (badge) badge.textContent = mode === "editor" ? "Output: In Editor" : "Output: Gemini Tab";
}

function updateApiCallsUi() {
  const pill = el("api-calls-pill");
  if (!pill) return;
  pill.textContent = `API: ${state.apiCallsCount}`;
  pill.title = `Session Gemini API calls — Total: ${state.apiCallsCount} (Succeeded: ${state.apiCallsOk}, Failed: ${state.apiCallsFailed})`;
}

class FatalGeminiError extends Error {
  constructor(message) {
    super(message);
    this.name = "FatalGeminiError";
  }
}

function ensureGeminiKeyOrPrompt() {
  if (getActiveGeminiKey()) return true;
  el("key-vault-modal")?.classList.remove("hidden");
  el("new-key-value")?.focus();
  return false;
}

async function requestGeminiFix(payload, signal = null, allowRateLimitRetry = false) {
  // Short-lived cache prevents redundant identical Gemini requests on accidental re-clicks
  const cacheKey = [
    payload.problemTitle || "",
    payload.language || "",
    payload.model || "",
    payload.includeExplanation ? "1" : "0",
    payload.code || "",
    payload.errorOutput || "",
    payload.userInstruction || "",
  ].join("||");

  if (state.geminiFixCache.has(cacheKey)) {
    return state.geminiFixCache.get(cacheKey);
  }

  const maxClientTries = allowRateLimitRetry ? 3 : 2;
  for (let i = 0; i < maxClientTries; i++) {
    const keyBeforeTry = getActiveGeminiKey();
    try {
      const res = await apiFetch("/api/gemini/fix", {
        method: "POST",
        signal,
        body: JSON.stringify(payload),
      });
      const used = Math.max(1, Number(res.apiCallsMade) || 1);
      state.apiCallsCount += used;
      state.apiCallsOk += 1;
      if (used > 1) state.apiCallsFailed += (used - 1);
      updateApiCallsUi();

      if (!res.code || !String(res.code).trim()) {
        throw new Error("Gemini returned empty source code; keeping your existing editor code.");
      }

      if (state.geminiFixCache.size > 40) {
        const firstKey = state.geminiFixCache.keys().next().value;
        state.geminiFixCache.delete(firstKey);
      }
      state.geminiFixCache.set(cacheKey, res);
      return res;
    } catch (err) {
      if (err.name === "AbortError") throw err;
      state.apiCallsCount += 1;
      state.apiCallsFailed += 1;
      updateApiCallsUi();

      const msg = String(err.message || "");
      const isQuotaOrKeyErr = /401|403|429|quota|rate limit|invalid or restricted/i.test(msg);
      if (isQuotaOrKeyErr) {
        const rotated = rotateToNextKey(keyBeforeTry);
        if (rotated && i + 1 < maxClientTries) {
          if (state.hailRunning) {
            appendHailStep(`🔑 Switched to backup key '${rotated.label}' after quota/key limit and retrying...`);
          }
          continue;
        }
      }

      if (/401|403|invalid or restricted|404|not found|paste your gemini/i.test(msg)) {
        throw new FatalGeminiError(msg);
      }

      const isTransient = /429|quota|rate limit|timeout|network|502|503|504/i.test(msg);
      if (isTransient && i + 1 < maxClientTries) {
        if (state.hailRunning) {
          appendHailStep(`⏳ Gemini rate-limit/transient error (${msg}). Waiting 4s before retry...`, "err");
        }
        await new Promise((resolve, reject) => {
          const t = setTimeout(resolve, 4000);
          if (signal) {
            signal.addEventListener("abort", () => {
              clearTimeout(t);
              reject(new DOMException("Aborted", "AbortError"));
            }, { once: true });
          }
        });
        continue;
      }
      throw err;
    }
  }
}

async function handleGeminiFix() {
  if (!ensureGeminiKeyOrPrompt()) return;
  if (state.geminiInFlight) return;
  state.geminiInFlight = true;

  const targetMode = el("gemini-target")?.value || "tab";
  const includeExplanation = el("explain-toggle").checked;
  const btn = el("gemini-fix-btn");
  btn.disabled = true;
  btn.textContent = "Asking Gemini...";
  if (targetMode === "tab" || includeExplanation) {
    switchOutputTab("gemini");
  }
  el("gemini-meta").textContent = "Generating...";
  el("editor-status").textContent = "Generating Gemini solution...";

  try {
    if (state.selectedTask?.cmid && !state.selectedTask.descriptionText && state.sessionId !== "sample-preview") {
      await ensureSelectedTaskDetailsLoaded(state.selectedTask.cmid);
    }

    const res = await requestGeminiFix({
      code: el("code-editor").value,
      language: getCurrentLanguage(),
      problemTitle: state.selectedTask?.name || "Programming Task",
      problemDescription: state.selectedTask?.descriptionText || "",
      errorOutput: state.lastRunError || (el("console-output").textContent.includes("DETAILS") ? el("console-output").textContent : ""),
      stdin: el("stdin-input").value,
      includeExplanation,
      model: el("gemini-model").value,
      userInstruction: el("gemini-instruction").value.trim(),
    });

    state.lastGeminiCode = res.code || "";
    el("gemini-code-preview").textContent = state.lastGeminiCode;
    el("gemini-meta").textContent = `Model: ${res.modelUsed} · ${includeExplanation ? "With explanation" : "Code only"} · Target: ${targetMode === "editor" ? "In Editor" : "Gemini Tab"}`;

    const expBox = el("gemini-explanation");
    if (includeExplanation && res.explanation) {
      expBox.textContent = res.explanation;
      expBox.classList.remove("hidden");
    } else {
      expBox.classList.add("hidden");
      expBox.textContent = "";
    }

    el("apply-gemini-btn").disabled = !state.lastGeminiCode;
    el("copy-gemini-btn").disabled = !state.lastGeminiCode;

    if (targetMode === "editor" && state.lastGeminiCode) {
      el("code-editor").value = state.lastGeminiCode;
      saveCurrentDraft();
      el("editor-status").textContent = "✨ Gemini code placed in editor";
    } else {
      el("editor-status").textContent = "Gemini response ready in tab";
    }
  } catch (err) {
    el("gemini-meta").textContent = `Error: ${err.message}`;
    el("editor-status").textContent = "Gemini error";
  } finally {
    state.geminiInFlight = false;
    btn.disabled = false;
    btn.textContent = "✨ Ask Gemini (Code / Fix)";
  }
}

function setAutomationBusy(isBusy, activeLabel = "") {
  state.hailRunning = isBusy;
  el("hail-mary-btn").disabled = isBusy;
  el("max-mary-btn").disabled = isBusy;
  el("max-mary-scope").disabled = isBusy;
  el("stop-hail-btn").classList.toggle("hidden", !isBusy);
  el("stop-max-mary-btn").classList.toggle("hidden", !isBusy);
  if (isBusy && activeLabel) {
    el("max-mary-btn").textContent = activeLabel;
  } else {
    updateTickedCountUi(false);
  }
}

async function runHailMaryForSelectedTask(cap, signal, prefetchedDetails = null, isBatch = false) {
  const canGradeOnMoodle = Boolean(state.selectedTask?.cmid && state.sessionId && state.sessionId !== "sample-preview");
  let vplDetails = prefetchedDetails;
  if (canGradeOnMoodle && (!state.selectedTask.descriptionText || !state.vplFileMap[state.selectedTask.cmid])) {
    appendHailStep("Loading question & expected VPL filename from Moodle...");
    vplDetails = await ensureSelectedTaskDetailsLoaded(state.selectedTask.cmid);
  }

  if (canGradeOnMoodle && vplDetails && !vplDetails.editable) {
    appendHailStep(`🔒 ${state.selectedTask.name}: ${vplDetails.statusMessage || "VPL editor is locked/past due on Moodle."}`, "err");
    return "locked";
  }

  const probTitle = state.selectedTask?.name || "Programming Task";
  const probDesc = state.selectedTask?.descriptionText || "";
  if (probDesc) {
    const snippet = probDesc.length > 220 ? `${probDesc.slice(0, 220)}...` : probDesc;
    appendHailStep(`📋 Question (${probTitle}): ${snippet}`);
  } else {
    appendHailStep(`⚠️ Question (${probTitle}): No problem statement text found on Moodle.`);
  }

  const badge = el("hail-count-badge");

  // Only pre-generate with Gemini if running offline without Moodle VPL test cases
  if (!canGradeOnMoodle && isStarterOrBlankCode(el("code-editor").value)) {
    appendHailStep(`Offline preview mode with empty boilerplate — asking Gemini to write initial solution...`);
    const initFix = await requestGeminiFix({
      code: el("code-editor").value,
      language: getCurrentLanguage(),
      problemTitle: probTitle,
      problemDescription: probDesc,
      errorOutput: "Write a complete working solution solving the problem statement.",
      stdin: el("stdin-input").value,
      includeExplanation: false,
      model: el("gemini-model").value,
      userInstruction: el("gemini-instruction").value.trim(),
    }, signal, true);
    el("code-editor").value = initFix.code;
    saveCurrentDraft();
  }

  for (let attempt = 1; attempt <= cap; attempt++) {
    if (signal.aborted) {
      appendHailStep("Stopped by user.", "err");
      return "aborted";
    }

    badge.textContent = `${attempt}/${cap}`;
    const isBlankStarter = isStarterOrBlankCode(el("code-editor").value);

    // Boilerplate-first optimization: run Attempt 1 directly on Moodle VPL Evaluate (0 Gemini calls spent)
    // to obtain exact expected input/output test cases, then send question + test diffs to Gemini!
    const useDirectVpl = canGradeOnMoodle && (el("runner-mode").value === "vpl" || isBlankStarter);
    let evalRes;

    if (useDirectVpl) {
      appendHailStep(isBlankStarter
        ? `Attempt ${attempt}/${cap}: Running boilerplate on Moodle VPL first to capture exact test cases (0 Gemini calls used)...`
        : `Attempt ${attempt}/${cap}: Saving & evaluating on Moodle VPL...`);
      evalRes = await apiFetch("/api/run", {
        method: "POST",
        signal,
        body: JSON.stringify({
          code: el("code-editor").value,
          stdin: el("stdin-input").value,
          mode: "vpl-evaluate",
          cmid: state.selectedTask.cmid,
          language: getCurrentLanguage(),
          fileName: getCurrentFileName(),
        }),
      });
      renderConsoleResult(evalRes);
    } else {
      appendHailStep(`Attempt ${attempt}/${cap}: Compiling & running locally...`);
      evalRes = await apiFetch("/api/run", {
        method: "POST",
        signal,
        body: JSON.stringify({
          code: el("code-editor").value,
          stdin: el("stdin-input").value,
          mode: "local",
          cmid: state.selectedTask?.cmid || null,
          language: getCurrentLanguage(),
          fileName: getCurrentFileName(),
        }),
      });
      renderConsoleResult(evalRes);

      if (canGradeOnMoodle && evalRes.stage !== "compile") {
        appendHailStep(`Local compiled cleanly (${evalRes.durationMs}ms). Evaluating on Moodle VPL for 10/10 points...`);
        evalRes = await apiFetch("/api/run", {
          method: "POST",
          signal,
          body: JSON.stringify({
            code: el("code-editor").value,
            stdin: el("stdin-input").value,
            mode: "vpl-evaluate",
            cmid: state.selectedTask.cmid,
            language: getCurrentLanguage(),
            fileName: getCurrentFileName(),
          }),
        });
        renderConsoleResult(evalRes);
      }
    }

    if (evalRes.success) {
      const scoreNote = evalRes.gradeText ? ` · Points: ${evalRes.gradeText}` : "";
      appendHailStep(`✅ ${probTitle} passed on Attempt ${attempt}!${scoreNote} (${evalRes.durationMs}ms)`, "ok");
      el("editor-status").textContent = `Hail Mary passed (#${attempt})`;
      if (!isBatch && evalRes.stage === "vpl-evaluate" && state.courseDetail?.courseId) {
        setTimeout(() => loadCourseGrades(state.courseDetail.courseId), 1500);
      }
      return "passed";
    }

    const scoreInfo = evalRes.gradeText ? `Points: ${evalRes.gradeText}\n` : "";
    const errorText = evalRes.combinedError || evalRes.stderr || "Compilation/evaluation failed.";
    if (evalRes.stage === "vpl-save" || /not available|locked|past due|rejected save/i.test(errorText)) {
      appendHailStep(`🔒 Skipping ${probTitle}: Moodle VPL unavailable/locked (${errorText}).`, "err");
      return "locked";
    }

    appendHailStep(`❌ Attempt ${attempt} (${evalRes.stage}):\n${scoreInfo}${errorText}`, "err", errorText);

    if (attempt === cap) {
      appendHailStep(`Reached max cap (${cap} attempts) for '${probTitle}'.`, "err");
      return "failed";
    }

    appendHailStep(`Sending question + captured test cases/errors to Gemini (${el("gemini-model").value})...`);
    const fixRes = await requestGeminiFix({
      code: el("code-editor").value,
      language: getCurrentLanguage(),
      problemTitle: probTitle,
      problemDescription: state.selectedTask?.descriptionText || probDesc,
      errorOutput: `${scoreInfo}${errorText}`.trim(),
      stdin: el("stdin-input").value,
      includeExplanation: false,
      model: el("gemini-model").value,
      userInstruction: el("gemini-instruction").value.trim(),
    }, signal, true);

    el("code-editor").value = fixRes.code;
    saveCurrentDraft();
    state.lastGeminiCode = fixRes.code;
    el("gemini-code-preview").textContent = fixRes.code;
    el("apply-gemini-btn").disabled = false;
    el("copy-gemini-btn").disabled = false;
    appendHailStep(`✨ Applied Gemini code (Attempt ${attempt} fix). Evaluating...`);
  }

  return "failed";
}

async function handleHailMary() {
  if (!ensureGeminiKeyOrPrompt()) return;

  if (state.hailRunning) return;
  state.hailAbort = new AbortController();
  const cap = parseInt(el("hail-mary-cap").value, 10) || 5;

  setAutomationBusy(true);
  switchOutputTab("hail");
  el("hail-log").innerHTML = "";
  el("hail-progress-wrap").classList.add("hidden");
  el("hail-count-badge").classList.remove("hidden");

  try {
    await runHailMaryForSelectedTask(cap, state.hailAbort.signal);
  } catch (err) {
    if (err.name === "AbortError") {
      appendHailStep("Hail Mary aborted.", "err");
    } else {
      appendHailStep(`Hail Mary error: ${err.message}`, "err");
    }
  } finally {
    state.hailAbort = null;
    setAutomationBusy(false);
  }
}

async function handleMaxMary() {
  if (!ensureGeminiKeyOrPrompt()) return;

  if (state.hailRunning) return;

  const allTasks = getAllCourseTasks().filter((t) => t.modType !== "quiz");
  if (allTasks.length === 0) {
    alert("Load a course with VPL coding tasks first.");
    return;
  }

  const cap = parseInt(el("hail-mary-cap").value, 10) || 5;
  const scope = el("max-mary-scope")?.value || "unit";
  if (scope === "ticked" && allTasks.filter((t) => !!state.tickedMap[t.cmid]).length === 0) {
    alert("Tick one or more task/unit boxes on the left sidebar first (or choose Current Unit / Overkill).");
    if (window.innerWidth <= 900) setMobileSidebarOpen(true);
    return;
  }

  state.hailAbort = new AbortController();
  setAutomationBusy(true, "⚡ Max Mary Running...");
  switchOutputTab("hail");
  el("hail-log").innerHTML = "";
  el("hail-count-badge").classList.remove("hidden");
  const progWrap = el("hail-progress-wrap");
  const progBar = el("hail-progress-bar");
  progWrap.classList.remove("hidden");
  progBar.style.width = "0%";

  try {
    if (state.courseDetail?.courseId && state.sessionId && state.sessionId !== "sample-preview") {
      appendHailStep("Syncing latest Moodle course grades so confirmed 10/10 tasks are skipped...");
      await loadCourseGrades(state.courseDetail.courseId);
    }

    const ref = state.selectedTask || allTasks[0];
    const refGroup = ref.taskGroup || ref.sectionTitle;
    const refSection = ref.sectionTitle || refGroup;

    let queue;
    if (scope === "ticked") {
      const allTicked = allTasks.filter((t) => !!state.tickedMap[t.cmid] && t.modType !== "quiz");
      queue = allTicked.length > 1 ? allTicked.filter((t) => !isTaskTenOnTen(t)) : allTicked;
    } else if (scope === "section") {
      queue = allTasks.filter((t) => t.modType !== "quiz" && t.sectionTitle === refSection && !isTaskTenOnTen(t));
    } else if (scope === "overkill") {
      queue = allTasks.filter((t) => !isTaskTenOnTen(t));
    } else {
      // "unit": every unfinished task inside the current unit / task group
      queue = allTasks.filter((t) => (t.taskGroup || t.sectionTitle) === refGroup && !isTaskTenOnTen(t));
    }

    if (queue.length === 0) {
      progBar.style.width = "100%";
      appendHailStep(`🎉 Every task in '${scope === "unit" ? refGroup : scope === "section" ? refSection : scope}' is already verified 10 / 10!`, "ok");
      return;
    }

    appendHailStep(`⚡ Max Mary Queue (${queue.length} task(s), cap ${cap}/task): ${queue.map((q) => q.name).join(" → ")}`);

    let passed = 0;
    let skipped = 0;
    let locked = 0;
    let failed = 0;

    for (let i = 0; i < queue.length; i++) {
      if (state.hailAbort.signal.aborted) {
        appendHailStep("Max Mary stopped by user.", "err");
        break;
      }

      progBar.style.width = `${Math.round((i / queue.length) * 100)}%`;
      const task = queue[i];
      el("max-mary-btn").textContent = `⚡ ${i + 1}/${queue.length}: ${task.name}`;
      appendHailStep(`\n━━━ ⚡ [${i + 1}/${queue.length}] ${task.name} (${task.taskGroup || task.sectionTitle}) ━━━`);
      selectTask(task, false);

      let details = null;
      if (task.cmid && state.sessionId && state.sessionId !== "sample-preview") {
        details = await ensureSelectedTaskDetailsLoaded(task.cmid);
        if (details?.isDone || isTaskTenOnTen(task)) {
          appendHailStep(`⏭ Skipping ${task.name} — already ${details?.gradeText || state.gradeMap[task.cmid] || "10 / 10"}!`, "ok");
          delete state.tickedMap[task.cmid];
          persistTickedMap(false);
          skipped++;
          continue;
        }
      }

      try {
        const outcome = await runHailMaryForSelectedTask(cap, state.hailAbort.signal, details, true);
        if (outcome === "passed") {
          passed++;
          delete state.tickedMap[task.cmid];
          persistTickedMap(false);
          renderTaskTree();
        } else if (outcome === "locked") {
          locked++;
        } else if (outcome === "aborted") {
          break;
        } else {
          failed++;
        }
      } catch (taskErr) {
        if (taskErr.name === "AbortError") {
          appendHailStep("Max Mary aborted.", "err");
          break;
        }
        if (taskErr.name === "FatalGeminiError") {
          appendHailStep(`🛑 Stopping Max Mary: ${taskErr.message}`, "err");
          break;
        }
        appendHailStep(`❌ Error on ${task.name}: ${taskErr.message}`, "err");
        failed++;
      }
      progBar.style.width = `${Math.round(((i + 1) / queue.length) * 100)}%`;
    }

    appendHailStep(`\n🏁 Max Mary Complete — Passed: ${passed} · Already 10/10 Skipped: ${skipped} · Locked: ${locked} · Unresolved: ${failed}`, passed > 0 && failed === 0 ? "ok" : "");
    if (state.courseDetail?.courseId && state.sessionId && state.sessionId !== "sample-preview") {
      await loadCourseGrades(state.courseDetail.courseId);
    }
  } catch (err) {
    if (err.name === "AbortError") {
      appendHailStep("Max Mary aborted.", "err");
    } else {
      appendHailStep(`Max Mary error: ${err.message}`, "err");
    }
  } finally {
    state.hailAbort = null;
    setAutomationBusy(false);
  }
}

async function exportDocx(mode, triggerBtn) {
  const allTasks = getAllCourseTasks();
  let targets = [];
  if (mode === "current") {
    if (!state.selectedTask) {
      alert("Select a task first.");
      return;
    }
    targets = [state.selectedTask];
  } else if (mode === "unit") {
    if (!state.selectedTask) {
      alert("Select any task inside a unit first.");
      return;
    }
    const refGroup = state.selectedTask.taskGroup || state.selectedTask.sectionTitle;
    targets = allTasks.filter((t) => (t.taskGroup || t.sectionTitle) === refGroup);
  } else if (mode === "ticked") {
    targets = allTasks.filter((t) => !!state.tickedMap[t.cmid]);
    if (targets.length === 0) {
      alert("Tick one or more task/unit boxes on the left first (via ⚡ Max Mary).");
      return;
    }
  } else if (mode === "quizzes") {
    targets = allTasks.filter((t) => t.modType === "quiz");
    if (targets.length === 0) {
      alert("No quizzes found in this course.");
      return;
    }
  } else {
    targets = allTasks;
  }

  if (targets.length === 0) {
    alert("No tasks available to export.");
    return;
  }

  saveCurrentDraft();
  const oldLabel = triggerBtn.textContent;
  triggerBtn.disabled = true;
  triggerBtn.textContent = "Exporting...";

  try {
    const payload = {
      courseTitle: state.courseDetail?.courseTitle || "Moodle AI Studio Export",
      fetchMissingFromMoodle: state.sessionId && state.sessionId !== "sample-preview",
      items: targets.map((t) => {
        const isQuiz = t.modType === "quiz";
        const cachedQuiz = isQuiz ? state.quizCache[t.cmid] : null;
        const quizQuestions = isQuiz && cachedQuiz?.questions?.length
          ? cachedQuiz.questions.map((q) => {
              const g = state.quizGeminiCache[`${t.cmid}:${q.slot || q.number}`];
              return {
                number: q.number,
                questionText: q.questionText,
                options: (q.options || []).map((o) => `${o.label}) ${o.text}`),
                userAnswer: q.userAnswer || null,
                correctAnswer: q.correctAnswer || null,
                geminiAnswer: g?.bestAnswer || null,
                geminiExplanation: g?.explanation || null,
              };
            })
          : null;

        return {
          cmid: t.cmid,
          title: t.name,
          taskGroup: t.taskGroup || null,
          sectionTitle: t.sectionTitle || null,
          descriptionText: t.descriptionText || cachedQuiz?.introText || null,
          code: !isQuiz
            ? (state.selectedTask?.cmid === t.cmid
              ? el("code-editor").value
              : (state.draftMap[t.cmid] ?? null))
            : null,
          fileName: !isQuiz ? (state.vplFileMap[t.cmid] || null) : null,
          gradeText: state.gradeMap[t.cmid] || cachedQuiz?.gradeText || null,
          modType: t.modType || "vpl",
          quizQuestions,
        };
      }),
    };

    const headers = { "Content-Type": "application/json" };
    if (state.sessionId) headers["X-Session-Id"] = state.sessionId;

    const resp = await fetch("/api/export/docx", {
      method: "POST",
      headers,
      body: JSON.stringify(payload),
    });

    if (!resp.ok) {
      const errData = await resp.json().catch(() => ({}));
      throw new Error(errData.error || `Export failed (${resp.status})`);
    }

    const blob = await resp.blob();
    const url = URL.createObjectURL(blob);
    const a = document.createElement("a");
    const disp = resp.headers.get("Content-Disposition") || "";
    const fnMatch = disp.match(/filename="?([^";]+)"?/i);
    a.href = url;
    a.download = fnMatch?.[1] || "moodle-programs.docx";
    document.body.appendChild(a);
    a.click();
    a.remove();
    URL.revokeObjectURL(url);
  } catch (err) {
    alert(`DOCX export error: ${err.message}`);
  } finally {
    triggerBtn.disabled = false;
    triggerBtn.textContent = oldLabel;
  }
}

function appendHailStep(text, type = "", diffSourceText = "") {
  const div = document.createElement("div");
  div.className = `hail-step ${type}`.trim();

  const textNode = document.createElement("div");
  textNode.textContent = text;
  div.appendChild(textNode);

  if (diffSourceText) {
    const cases = parseVplTestCases(diffSourceText);
    if (cases.length > 0) {
      const grid = document.createElement("div");
      grid.className = "test-diff-grid";
      grid.style.marginTop = "8px";
      renderDiffCardsInto(grid, cases);
      div.appendChild(grid);
    }
  }

  const logEl = el("hail-log");
  logEl.appendChild(div);
  const outPanel = el("out-hail");
  outPanel.scrollTop = outPanel.scrollHeight;
}

function switchOutputTab(tab) {
  document.querySelectorAll("[data-out-tab]").forEach((btn) => {
    btn.classList.toggle("active", btn.dataset.outTab === tab);
  });
  el("out-console").classList.toggle("hidden", tab !== "console");
  el("out-hail").classList.toggle("hidden", tab !== "hail");
  el("out-gemini").classList.toggle("hidden", tab !== "gemini");
  el("out-raw")?.classList.toggle("hidden", tab !== "raw");
}

async function copyText(text, btn) {
  if (!text) return;
  try {
    await navigator.clipboard.writeText(text);
    const old = btn.textContent;
    btn.textContent = "Copied!";
    setTimeout(() => { btn.textContent = old; }, 1200);
  } catch {}
}

function escapeHtml(str) {
  return String(str)
    .replaceAll("&", "&amp;")
    .replaceAll("<", "&lt;")
    .replaceAll(">", "&gt;")
    .replaceAll('"', "&quot;");
}

function setWorkspaceMode(mode) {
  const isQuiz = mode === "quiz";
  el("quiz-workspace")?.classList.toggle("hidden", !isQuiz);
  document.querySelector(".editor-toolbar")?.classList.toggle("hidden", isQuiz);
  document.querySelector(".editor-grid")?.classList.toggle("hidden", isQuiz);
  document.querySelector(".results-card")?.classList.toggle("hidden", isQuiz);
  el("load-vpl-btn")?.classList.toggle("hidden", isQuiz);
  el("save-vpl-btn")?.classList.toggle("hidden", isQuiz);
}

async function loadSelectedQuiz(cmid, startAttempt = false) {
  const statusEl = el("quiz-status-text");
  const listEl = el("quiz-questions-list");
  if (statusEl) statusEl.textContent = startAttempt ? "Starting quiz attempt on Moodle..." : "Loading quiz from Moodle...";
  if (listEl) listEl.innerHTML = `<div class="muted" style="padding:12px">Loading quiz questions...</div>`;

  try {
    const endpoint = startAttempt
      ? `/api/quiz/${encodeURIComponent(cmid)}/start`
      : `/api/quiz/${encodeURIComponent(cmid)}`;
    const quiz = await apiFetch(endpoint, { method: startAttempt ? "POST" : "GET" });
    state.quizCache[cmid] = quiz;
    if (quiz.introText && state.selectedTask?.cmid === cmid) {
      state.selectedTask.descriptionText = quiz.introText;
      el("prob-desc").textContent = quiz.introText;
    } else if (state.selectedTask?.cmid === cmid && !state.selectedTask.descriptionText) {
      el("prob-desc").textContent = quiz.statusMessage || "Quiz loaded.";
    }
    if (quiz.gradeText) {
      state.gradeMap[cmid] = quiz.gradeText;
      localStorage.setItem("moodle_grade_map", JSON.stringify(state.gradeMap));
      updateSelectedGradeUi(cmid);
    }
    if (state.selectedTask?.cmid === cmid) {
      renderQuizWorkspace(quiz);
    }
  } catch (err) {
    if (statusEl) statusEl.textContent = `Error: ${err.message}`;
    if (listEl) listEl.innerHTML = `<div class="muted" style="padding:12px">${escapeHtml(err.message)}</div>`;
  }
}

function renderQuizWorkspace(quiz) {
  const statusEl = el("quiz-status-text");
  const modePill = el("quiz-mode-pill");
  const startBtn = el("quiz-start-btn");
  const askAllBtn = el("quiz-ask-all-btn");
  const listEl = el("quiz-questions-list");
  if (!listEl) return;

  if (!quiz) {
    if (modePill) modePill.textContent = "QUIZ";
    if (statusEl) statusEl.textContent = "Sign in to Moodle to load live quiz questions.";
    if (startBtn) startBtn.classList.add("hidden");
    if (askAllBtn) askAllBtn.disabled = true;
    listEl.innerHTML = "";
    return;
  }

  if (modePill) modePill.textContent = (quiz.attemptMode || "quiz").toUpperCase();
  if (statusEl) statusEl.textContent = quiz.statusMessage || "";
  if (startBtn) startBtn.classList.toggle("hidden", !quiz.canStartAttempt || quiz.questions?.length > 0);
  if (askAllBtn) askAllBtn.disabled = !(quiz.questions?.length > 0);

  listEl.innerHTML = "";
  const questions = quiz.questions || [];
  if (questions.length === 0) {
    listEl.innerHTML = `<div class="muted" style="padding:12px">${escapeHtml(quiz.statusMessage || "No questions found.")}</div>`;
    return;
  }

  questions.forEach((q) => {
    const cacheKey = `${quiz.cmid}:${q.slot || q.number}`;
    const card = document.createElement("div");
    card.className = "quiz-q-card";

    const head = document.createElement("div");
    head.className = "quiz-q-head";
    head.innerHTML = `
      <div style="display:flex;align-items:center;gap:8px;flex-wrap:wrap">
        <span class="pill accent">Q${escapeHtml(q.number)}</span>
        <span class="pill subtle">${escapeHtml(q.questionType || "question")}</span>
        ${q.stateText ? `<span class="muted" style="font-size:12px">${escapeHtml(q.stateText)}</span>` : ""}
      </div>
    `;

    const askBtn = document.createElement("button");
    askBtn.type = "button";
    askBtn.className = "btn ai small";
    askBtn.textContent = "✨ Ask Gemini";
    head.appendChild(askBtn);

    const qTextEl = document.createElement("pre");
    qTextEl.className = "quiz-q-text";
    qTextEl.textContent = q.questionText || "(No question text)";

    const optsWrap = document.createElement("div");
    optsWrap.className = "quiz-options-list";
    (q.options || []).forEach((opt) => {
      const row = document.createElement("div");
      row.className = "quiz-opt-row" + (opt.isSelected ? " selected" : "");
      row.textContent = `${opt.label}) ${opt.Text ?? opt.text ?? ""}`;
      optsWrap.appendChild(row);
    });

    const metaLines = [];
    if (q.userAnswer) metaLines.push(`Your Answer: ${q.userAnswer}`);
    if (q.correctAnswer) metaLines.push(`Correct Answer: ${q.correctAnswer}`);
    if (q.feedbackText) metaLines.push(`Feedback: ${q.feedbackText}`);
    const metaDiv = document.createElement("div");
    metaDiv.className = "muted";
    metaDiv.style.fontSize = "12px";
    metaDiv.textContent = metaLines.join("  |  ");

    const geminiBox = document.createElement("div");
    geminiBox.className = "quiz-gemini-box";
    const renderGeminiBox = (gRes) => {
      if (!gRes) {
        geminiBox.classList.add("hidden");
        geminiBox.innerHTML = "";
        return;
      }
      geminiBox.classList.remove("hidden");
      geminiBox.innerHTML = `
        <div class="quiz-gemini-ans">✨ Gemini Answer (${escapeHtml(gRes.modelUsed || "")}): ${escapeHtml(gRes.bestAnswer || "")}</div>
        ${gRes.explanation ? `<div>${escapeHtml(gRes.explanation)}</div>` : ""}
      `;
    };
    renderGeminiBox(state.quizGeminiCache[cacheKey]);

    askBtn.addEventListener("click", async () => {
      await askGeminiForQuizQuestion(quiz, q, askBtn, renderGeminiBox);
    });

    card.appendChild(head);
    card.appendChild(qTextEl);
    if (q.options?.length) card.appendChild(optsWrap);
    if (metaLines.length) card.appendChild(metaDiv);
    card.appendChild(geminiBox);
    listEl.appendChild(card);
  });
}

async function askGeminiForQuizQuestion(quiz, q, btn, onDone) {
  if (!ensureGeminiKeyOrPrompt()) return;
  const cacheKey = `${quiz.cmid}:${q.slot || q.number}`;
  const oldText = btn ? btn.textContent : "";
  if (btn) {
    btn.disabled = true;
    btn.textContent = "Thinking...";
  }

  try {
    const payload = {
      quizTitle: state.selectedTask?.name || quiz.title || "Moodle Quiz",
      questionNumber: String(q.number || "1"),
      questionText: q.questionText || "",
      options: (q.options || []).map((o) => `${o.label}) ${o.Text ?? o.text ?? ""}`),
      questionType: q.questionType || null,
      model: el("gemini-model")?.value || "gemini-3.5-flash",
      userInstruction: el("gemini-instruction")?.value?.trim() || "",
    };

    const res = await requestGeminiWithKeyRotation("/api/gemini/quiz", payload);
    state.quizGeminiCache[cacheKey] = res;
    localStorage.setItem("moodle_quiz_gemini_cache", JSON.stringify(state.quizGeminiCache));
    if (onDone) onDone(res);
  } catch (err) {
    alert(`Gemini Quiz Error (Q${q.number}): ${err.message}`);
  } finally {
    if (btn) {
      btn.disabled = false;
      btn.textContent = oldText || "✨ Ask Gemini";
    }
  }
}

async function askGeminiAllQuizQuestions() {
  const task = state.selectedTask;
  const quiz = task ? state.quizCache[task.cmid] : null;
  if (!quiz || !quiz.questions?.length) return;
  if (!ensureGeminiKeyOrPrompt()) return;

  const btn = el("quiz-ask-all-btn");
  const old = btn.textContent;
  btn.disabled = true;
  let idx = 0;
  try {
    for (const q of quiz.questions) {
      idx++;
      btn.textContent = `Solving ${idx}/${quiz.questions.length}...`;
      const cacheKey = `${quiz.cmid}:${q.slot || q.number}`;
      if (state.quizGeminiCache[cacheKey]) continue;
      await askGeminiForQuizQuestion(quiz, q, null, null);
    }
    renderQuizWorkspace(quiz);
  } finally {
    btn.disabled = false;
    btn.textContent = old;
  }
}

async function requestGeminiWithKeyRotation(endpoint, bodyObj) {
  const attemptedKeyIds = new Set();
  while (true) {
    const active = getActiveKeyObj();
    if (!active) throw new Error("Add a Gemini API key in 🔑 Keys first.");
    attemptedKeyIds.add(active.id);
    try {
      const data = await apiFetch(endpoint, {
        method: "POST",
        headers: { "X-Gemini-Key": active.key },
        body: JSON.stringify(bodyObj),
      });
      recordApiCall(true, data.apiCallsMade || 1);
      return data;
    } catch (err) {
      const isQuota = /429|quota|rate limit/i.test(err.message || "");
      if (isQuota && state.autoRotateKeys && state.keyVault.length > attemptedKeyIds.size) {
        const nextKey = state.keyVault.find((k) => !attemptedKeyIds.has(k.id));
        if (nextKey) {
          state.activeKeyId = nextKey.id;
          localStorage.setItem("moodle_active_key_id", nextKey.id);
          renderKeySelectUi();
          continue;
        }
      }
      recordApiCall(false, 1);
      throw err;
    }
  }
}

init();
