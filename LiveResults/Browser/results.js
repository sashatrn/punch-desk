// Adapted from iof-reports src/templates/viewer.njk and individual-view.njk. See /assets/iof-reports.LICENSE.
const stageTabs = document.getElementById("stage-tabs");
const overallStatus = document.getElementById("overall-status");
const eventHeader = document.getElementById("event-header");
const leftLogo = document.getElementById("event-logo-left");
const rightLogo = document.getElementById("event-logo-right");
const groups = document.getElementById("groups");
const connection = document.getElementById("connection");
const updatedAt = document.getElementById("updated-at");
const autoScroll = document.getElementById("auto-scroll");
const teamToggle = document.getElementById("team-toggle");
const teamResults = document.getElementById("team-results");
const teamGroups = document.getElementById("team-groups");
const fullscreen = document.getElementById("fullscreen");
const viewerControls = document.getElementById("viewer-controls");
const viewerActions = document.getElementById("viewer-actions");
const panelToggle = document.getElementById("panel-toggle");
const eventsUrl = location.pathname.replace(/\/$/, "") + "/events";
const clock = new Intl.DateTimeFormat("uk-UA", { timeStyle: "medium" });
let lastSnapshot;
let showTeams = true;
const openRelayRosters = new Set();

function makeCell(tag, value, className) {
  const cell = document.createElement(tag);
  cell.textContent = value ?? "—";
  if (className) cell.className = className;
  if (tag === "th") cell.scope = "col";
  return cell;
}

function buildTable(group, snapshot) {
  const { showPoints, stages, totalLabel, rogaineRules, isRelay, isTeamRogaine } = snapshot;
  const overall = Boolean(stages);
  const section = document.createElement("section");
  section.className = "class-block";
  const heading = document.createElement("h2");
  heading.textContent = group.timeLimit ? `${group.name} · Ліміт ${group.timeLimit} год` : group.name;

  const wrap = document.createElement("div");
  wrap.className = "table-wrap";
  const table = document.createElement("table");
  table.setAttribute("aria-label", group.name);
  const header = table.createTHead().insertRow();
  const headings = isRelay ? ["Місце", "Команда", "Склад і етапи"]
    : isTeamRogaine ? ["Місце", "Команда", "Склад"] : ["Місце", "Учасник", "Клуб"];
  if (overall) headings.push(...stages, totalLabel);
  else if (rogaineRules) headings.push("Час", "Бали за КП", "Штраф", "Підсумок");
  else if (isRelay) headings.push("Час");
  else {
    headings.push("Час", "Відставання");
    if (showPoints) headings.push("Бали");
  }
  headings.push("Статус");
  for (const label of headings) header.append(makeCell("th", label));

  const body = table.createTBody();
  for (const result of group.rows) {
    const row = body.insertRow();
    row.append(
      makeCell("td", result.place, "numeric"),
      makeCell("td", result.name),
      isRelay ? buildRelayRoster(result) : makeCell("td", (isTeamRogaine ? result.members.join(", ") : result.club) || "—",
        isTeamRogaine ? "team-roster" : "")
    );
    if (overall) {
      for (const stage of result.stageResults) {
        const text = [stage.value, stage.status].filter(value => value !== null).join(" · ");
        row.append(makeCell("td", text, stage.status ? "result-issue" : "numeric"));
      }
      row.append(makeCell("td", result.total, "numeric"));
    } else if (rogaineRules) {
      row.append(makeCell("td", result.time, "numeric"), makeCell("td", result.collected, "numeric"),
        makeCell("td", result.penalty, "numeric"), makeCell("td", result.net, "numeric"));
    } else if (isRelay) {
      row.append(makeCell("td", result.time, "numeric"));
    } else {
      row.append(makeCell("td", result.time, "numeric"), makeCell("td", result.behind, "numeric"));
      if (showPoints) row.append(makeCell("td", result.points, "numeric"));
    }
    row.append(makeCell("td", result.status, result.place === null ? "result-issue" : ""));
  }

  wrap.append(table);
  section.append(heading, wrap);
  return section;
}

function buildRelayRoster(result) {
  const cell = document.createElement("td");
  const details = document.createElement("details");
  const summary = document.createElement("summary");
  summary.textContent = result.progress;
  const legs = document.createElement("ol");
  for (const leg of result.legs) {
    const item = document.createElement("li");
    item.textContent = [leg.name ?? "Учасника не призначено", leg.course, leg.time,
      leg.total ? `разом ${leg.total}` : null, leg.status].filter(Boolean).join(" · ");
    if (leg.isIssue) item.classList.add("result-issue");
    legs.append(item);
  }
  details.open = openRelayRosters.has(result.name);
  details.addEventListener("toggle", () => {
    if (details.open) openRelayRosters.add(result.name);
    else openRelayRosters.delete(result.name);
  });
  details.append(summary, legs);
  cell.append(details);
  return cell;
}

function renderNavigation(tabs) {
  // Preserve focus when SSE updates the standings without changing the stage list.
  const links = [...stageTabs.children];
  if (links.length === tabs.length && tabs.every((tab, i) =>
    links[i].getAttribute("href") === tab.url && links[i].textContent === tab.name &&
    links[i].hasAttribute("aria-current") === tab.current)) return;

  stageTabs.replaceChildren(...tabs.map(tab => {
    const link = document.createElement("a");
    link.href = tab.url;
    link.textContent = tab.name;
    if (tab.current) link.setAttribute("aria-current", "page");
    return link;
  }));
  stageTabs.hidden = tabs.length === 0;
}

function tableScrollPositions(container) {
  const positions = new Map();
  for (const wrap of container.querySelectorAll(".table-wrap")) {
    if (wrap.scrollLeft !== 0) positions.set(wrap.firstElementChild.getAttribute("aria-label"), wrap.scrollLeft);
  }
  return positions;
}

function restoreTableScroll(container, positions) {
  for (const wrap of container.querySelectorAll(".table-wrap")) {
    const offset = positions.get(wrap.firstElementChild.getAttribute("aria-label"));
    if (offset !== undefined) wrap.scrollLeft = offset;
  }
}

function setLogo(image, url) {
  if (url && image.getAttribute("src") !== url) image.setAttribute("src", url);
  if (!url) image.removeAttribute("src");
  image.hidden = !url;
}

function render(snapshot) {
  const scrollTop = window.scrollY;
  const individualScroll = tableScrollPositions(groups);
  const teamScroll = tableScrollPositions(teamGroups);
  document.title = `${snapshot.title} · Живі результати`;
  document.getElementById("event-name").textContent = snapshot.title;
  setLogo(leftLogo, snapshot.logos?.left);
  setLogo(rightLogo, snapshot.logos?.right);
  eventHeader.classList.toggle("has-logos", !leftLogo.hidden || !rightLogo.hidden);
  document.getElementById("event-date").textContent = snapshot.date ?? "";
  document.getElementById("simulation").hidden = !snapshot.simulated;
  const scoringError = document.getElementById("scoring-error");
  scoringError.hidden = !snapshot.scoringError;
  scoringError.textContent = snapshot.scoringError ? `Помилка нарахування балів · ${snapshot.scoringError}` : "";
  updatedAt.textContent = `Оновлено о ${clock.format(new Date())}`;
  renderNavigation(snapshot.navigation ?? []);
  overallStatus.hidden = !snapshot.stages && !snapshot.rogaineRules;
  overallStatus.textContent = snapshot.rogaineRules ?? "";
  if (snapshot.stages) {
    const status = snapshot.provisional ? "Попередній підсумок" : "Підсумок";
    overallStatus.textContent = `${status} · ${snapshot.method}`;
  }
  groups.replaceChildren(...snapshot.groups.map(group => buildTable(group, snapshot)));
  renderTeams(snapshot);
  restoreTableScroll(groups, individualScroll);
  restoreTableScroll(teamGroups, teamScroll);
  window.scrollTo(0, scrollTop);
}

function renderTeams(snapshot) {
  teamToggle.hidden = !snapshot.showTeamResults;
  teamResults.hidden = teamToggle.hidden || !showTeams;
  teamGroups.replaceChildren();
  if (!snapshot.showTeamResults) return;

  if (snapshot.teamGroups.length === 0) {
    const empty = document.createElement("p");
    empty.textContent = "Командних результатів ще немає.";
    teamGroups.append(empty);
  }

  for (const group of snapshot.teamGroups) {
    const section = document.createElement("section");
    const heading = document.createElement("h3");
    heading.textContent = group.name;
    const wrap = document.createElement("div");
    wrap.className = "table-wrap";
    const table = document.createElement("table");
    table.setAttribute("aria-label", `Командний залік · ${group.name}`);
    const header = table.createTHead().insertRow();
    for (const label of ["Місце", "Команда", "Бали"]) header.append(makeCell("th", label));
    const body = table.createTBody();
    for (const team of group.teams) {
      body.insertRow().append(makeCell("td", team.place, "numeric"), makeCell("td", team.name), makeCell("td", team.points, "numeric"));
    }
    wrap.append(table);
    section.append(heading, wrap);
    teamGroups.append(section);
  }
}

teamToggle.addEventListener("click", () => {
  showTeams = !showTeams;
  teamToggle.setAttribute("aria-pressed", showTeams);
  teamResults.hidden = teamToggle.hidden || !showTeams;
});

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

function setPanelExpanded(expanded) {
  const moveFocus = !expanded && viewerActions.contains(document.activeElement);
  viewerActions.hidden = !expanded;
  viewerControls.classList.toggle("collapsed", !expanded);
  panelToggle.setAttribute("aria-expanded", expanded);
  panelToggle.textContent = expanded ? "Приховати панель" : "Показати панель";
  if (moveFocus) panelToggle.focus({ preventScroll: true });
}

panelToggle.addEventListener("click", () => setPanelExpanded(viewerActions.hidden));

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
    setPanelExpanded(!isFullscreen);
    fullscreen.setAttribute("aria-pressed", isFullscreen);
    fullscreen.textContent = isFullscreen ? "Вийти з повноекранного режиму" : "На весь екран";
  });
}

const updates = new EventSource(eventsUrl);
updates.onmessage = ({ data }) => {
  const snapshot = JSON.parse(data);
  if (data !== lastSnapshot) {
    render(snapshot);
    lastSnapshot = data;
  }
  connection.hidden = snapshot.groups.length > 0;
  connection.textContent = "Результатів ще немає.";
};
function clearStandings(message) {
  lastSnapshot = undefined;
  renderNavigation([]);
  overallStatus.hidden = true;
  groups.replaceChildren();
  teamGroups.replaceChildren();
  teamResults.hidden = teamToggle.hidden = true;
  document.title = "Живі результати";
  document.getElementById("event-name").textContent = "Живі результати";
  document.getElementById("event-date").textContent = "";
  document.getElementById("simulation").hidden = true;
  document.getElementById("scoring-error").hidden = true;
  updatedAt.textContent = "";
  connection.hidden = false;
  connection.textContent = message;
}

updates.addEventListener("competition-unavailable", () => clearStandings("Змагання недоступне."));
updates.onerror = () => {
  if (updates.readyState === EventSource.CLOSED) {
    clearStandings("Не вдалося відкрити живі результати.");
    return;
  }
  connection.hidden = false;
  connection.textContent = "З’єднання з «Відміткою» втрачено. Очікуємо відновлення…";
};
