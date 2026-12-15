// Adapted from iof-reports src/templates/viewer.njk and individual-view.njk. See /assets/iof-reports.LICENSE.
const groups = document.getElementById("groups");
const connection = document.getElementById("connection");
const updatedAt = document.getElementById("updated-at");
const autoScroll = document.getElementById("auto-scroll");
const fullscreen = document.getElementById("fullscreen");
const standingsUrl = location.pathname.replace(/\/$/, "") + "/standings";
const clock = new Intl.DateTimeFormat("uk-UA", { timeStyle: "medium" });
let lastSnapshot;

function makeCell(tag, value, className) {
  const cell = document.createElement(tag);
  cell.textContent = value ?? "—";
  if (className) cell.className = className;
  if (tag === "th") cell.scope = "col";
  return cell;
}

function buildTable(group, showPoints) {
  const section = document.createElement("section");
  section.className = "class-block";
  const heading = document.createElement("h2");
  heading.textContent = group.name;

  const wrap = document.createElement("div");
  wrap.className = "table-wrap";
  const table = document.createElement("table");
  table.setAttribute("aria-label", group.name);
  const header = table.createTHead().insertRow();
  const headings = ["Місце", "Учасник", "Клуб", "Час", "Відставання"];
  if (showPoints) headings.push("Бали");
  headings.push("Статус");
  for (const label of headings) header.append(makeCell("th", label));

  const body = table.createTBody();
  for (const result of group.rows) {
    const row = body.insertRow();
    row.append(
      makeCell("td", result.place, "numeric"),
      makeCell("td", result.name),
      makeCell("td", result.club || "—"),
      makeCell("td", result.time, "numeric"),
      makeCell("td", result.behind, "numeric")
    );
    if (showPoints) row.append(makeCell("td", result.points, "numeric"));
    row.append(makeCell("td", result.status, result.place === null ? "result-issue" : ""));
  }

  wrap.append(table);
  section.append(heading, wrap);
  return section;
}

function render(snapshot) {
  const scrollTop = window.scrollY;
  document.title = `${snapshot.title} · Живі результати`;
  document.getElementById("event-name").textContent = snapshot.title;
  document.getElementById("event-date").textContent = snapshot.date;
  document.getElementById("simulation").hidden = !snapshot.simulated;
  updatedAt.textContent = `Оновлено о ${clock.format(new Date())}`;
  groups.replaceChildren(...snapshot.groups.map(group => buildTable(group, snapshot.showPoints)));
  window.scrollTo(0, scrollTop);
}

async function refresh() {
  try {
    const response = await fetch(standingsUrl, { signal: AbortSignal.timeout(5000) });
    if (!response.ok) throw new Error(response.status);
    const payload = await response.text();
    const snapshot = JSON.parse(payload);
    if (payload !== lastSnapshot) {
      render(snapshot);
      lastSnapshot = payload;
    }
    connection.hidden = snapshot.groups.length > 0;
    connection.textContent = "Результатів ще немає.";
  } catch {
    connection.hidden = false;
    connection.textContent = "Не вдалося оновити результати. Перевірте, чи «Відмітка» відкрита.";
  } finally {
    window.setTimeout(refresh, 5000);
  }
}

let running = false;
let direction = 1;
let lastTick = 0;
let pauseUntil = 0;
let virtualScrollTop = 0;
let scrollFrame;

function scrollStep(timestamp) {
  if (!running) return;
  const elapsed = lastTick ? Math.min(timestamp - lastTick, 50) : 0;
  lastTick = timestamp;
  const scrollable = document.scrollingElement;
  const maxScroll = Math.max(0, scrollable.scrollHeight - scrollable.clientHeight);
  if (maxScroll > 0 && timestamp >= pauseUntil) {
    if (Math.abs(scrollable.scrollTop - virtualScrollTop) > 1) {
      virtualScrollTop = scrollable.scrollTop;
    }
    virtualScrollTop += direction * 0.045 * elapsed;
    if (virtualScrollTop >= maxScroll || virtualScrollTop < 0) {
      virtualScrollTop = Math.max(0, Math.min(virtualScrollTop, maxScroll));
      direction = virtualScrollTop === 0 ? 1 : -1;
      pauseUntil = timestamp + 1500;
    }
    scrollable.scrollTop = virtualScrollTop;
  }
  scrollFrame = requestAnimationFrame(scrollStep);
}

autoScroll.addEventListener("click", () => {
  running = !running;
  autoScroll.setAttribute("aria-pressed", running);
  if (running) {
    lastTick = 0;
    pauseUntil = 0;
    virtualScrollTop = window.scrollY;
    scrollFrame = requestAnimationFrame(scrollStep);
  } else {
    cancelAnimationFrame(scrollFrame);
  }
});

if (document.fullscreenEnabled) {
  fullscreen.hidden = false;
  fullscreen.addEventListener("click", async () => {
    try {
      if (document.fullscreenElement) await document.exitFullscreen();
      else await document.documentElement.requestFullscreen();
    } catch {
      fullscreen.textContent = "Повноекранний режим недоступний";
    }
  });
  document.addEventListener("fullscreenchange", () => {
    const isFullscreen = Boolean(document.fullscreenElement);
    fullscreen.setAttribute("aria-pressed", isFullscreen);
    fullscreen.textContent = isFullscreen ? "Вийти з повноекранного режиму" : "На весь екран";
  });
}

refresh();
