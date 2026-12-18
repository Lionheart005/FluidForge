import type { RunData } from "../../shared/types.js";

/**
 * 1-click agent handover prompts (plan section 3.1). Deterministic text templates -- no LLM involved. They point the
 * engineer's own workspace agent at files; they never contain results the agent could not read itself.
 */
export function initialBuildPrompt(project: string): string {
  return [
    `You are working on the FluidForge project "${project}".`,
    "",
    `1. Read docs/agent-playbook.md and src/projects/${project}/.control-room/AGENT_BRIEF.md completely before editing anything, including every attachment it lists (src/projects/${project}/.control-room/attachments/).`,
    `2. Work only inside src/projects/${project}/. Never edit src/FluidForge/, schemas/, scripts/, studio/, tools/, tests/ or other projects.`,
    "3. Use the tested presets named in the brief. Every deviation is shown to the engineer; deviations not listed in the brief are marked as unapproved.",
    `4. Verify before you hand over: dotnet run --project src/FluidForge -- ${project} --check, --explain-workflow --format json --out results/${project}/workflow-graph.json, and --smoke-test --render (look at results/${project}/inspection/inspection-sheet.png).`,
    `5. Write src/projects/${project}/design_summary.md (template docs/templates/design_summary.template.md).`,
    `6. Report in src/projects/${project}/.control-room/logbook/: keep status.md current (max ~150 words, fixed headings) and append entries to entries.jsonl. Every specification change needs a SpecChange entry with the spec version and your reason.`,
    "",
    "A well-documented negative result is a valid deliverable. Do not change the goal to manufacture an improvement; ask in a Question entry instead."
  ].join("\n");
}

export function refinementPrompt(project: string, run: RunData | null, note: string): string {
  const d = (run?.diagnose ?? {}) as Record<string, any>;
  const counts = d.Counts ?? {};
  const dirLabel = run ? (run.dir.id ? `results/${project}/${run.dir.id}` : `results/${project}`) : `results/${project}`;
  const lines = [
    `Continue the FluidForge project "${project}" (rules: docs/agent-playbook.md, brief: src/projects/${project}/.control-room/AGENT_BRIEF.md).`,
    "",
    `Read ${dirLabel}/diagnose.json first. Current deterministic facts from that file:`
  ];
  if (counts.Total != null)
    lines.push(`- ${counts.Total} evaluations, ${counts.ValidPct ?? "?"} % valid, ${counts.MeshingFailed ?? 0} meshing failures, ${counts.GateAborted ?? 0} gate aborts, ${counts.SolverFailed ?? 0} solver failures.`);
  const reasons = Object.entries((d.FailureReasons ?? {}) as Record<string, number>).slice(0, 3);
  if (reasons.length) lines.push(`- Most frequent failure reasons: ${reasons.map(([k, v]) => `${k} (${v})`).join(", ")}.`);
  const tight = ((d.Constraints ?? []) as any[]).slice(0, 3).filter(c => c.Violated > 0);
  if (tight.length) lines.push(`- Most violated constraints: ${tight.map(c => `${c.Name} (${c.Violated} violations)`).join(", ")}.`);
  const hits = ((d.BoundaryHits ?? []) as any[]).filter(h => h.ChampionSide).slice(0, 3);
  if (hits.length) lines.push(`- Champion parameters pinned at a bound: ${hits.map(h => `${h.Parameter} (${h.ChampionSide})`).join(", ")}.`);
  const dead = ((d.ParameterImportance?.DeadParameters ?? []) as string[]);
  if (dead.length) lines.push(`- Parameters with almost no influence (ARD): ${dead.join(", ")}.`);
  const outcome = run?.specHistory?.Outcome;
  if (outcome) lines.push(`- Outcome against the reference specification: ${outcome.Classification} — ${outcome.Reason}`);
  if (lines.at(-1)?.startsWith("Read")) lines.push("- (no diagnose.json yet: run the project or `--diagnose` first)");
  lines.push(
    "",
    "Diagnose the cause before changing anything; prefer geometry/parameter changes over specification changes.",
    "Log what you test (Experiment) and what you find (Result) in the logbook; any specification change needs a SpecChange entry with your reason.",
    `Re-run --check and --smoke-test --render after changes.`
  );
  if (note.trim()) lines.push("", "Engineer's note:", note.trim().slice(0, 2000));
  return lines.join("\n");
}
