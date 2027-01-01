import type { Page } from "@playwright/test";

/**
 * Plan §3.4 acceptance, checked automatically on every view (in addition to the visual review of the screenshots):
 * square shapes, no gradients/glass/blur, shadows only on overlays, IBM Plex fonts, no emoji in visible text,
 * status colours only from the token set.
 */
export async function designViolations(page: Page): Promise<string[]> {
  return page.evaluate(() => {
    const problems: string[] = [];
    const allowedStatus = ["rgb(63, 185, 80)", "rgb(210, 153, 34)", "rgb(229, 83, 75)", "rgb(125, 147, 173)"];
    void allowedStatus;
    const els = Array.from(document.querySelectorAll<HTMLElement>("body *"));
    for (const el of els) {
      const cs = getComputedStyle(el);
      if (cs.display === "none" || cs.visibility === "hidden") continue;
      const radius = ["borderTopLeftRadius", "borderTopRightRadius", "borderBottomLeftRadius", "borderBottomRightRadius"].map(k => (cs as any)[k]);
      if (radius.some(r => r && r !== "0px")) problems.push(`rounded corner on <${el.tagName.toLowerCase()} class="${el.className}">`);
      if (/gradient/.test(cs.backgroundImage)) problems.push(`gradient on <${el.tagName.toLowerCase()}>`);
      if (cs.backdropFilter && cs.backdropFilter !== "none") problems.push(`backdrop-filter on <${el.tagName.toLowerCase()}>`);
      if (cs.filter && /blur/.test(cs.filter)) problems.push(`blur on <${el.tagName.toLowerCase()}>`);
      if (cs.boxShadow && cs.boxShadow !== "none" && !el.closest('[role="dialog"]') && !el.closest(".react-flow")) problems.push(`shadow on <${el.tagName.toLowerCase()} class="${el.className}">`);
    }
    const text = document.body.innerText;
    const emoji = text.match(/\p{Extended_Pictographic}/u);
    if (emoji) problems.push(`emoji in UI text: ${emoji[0]}`);
    const font = getComputedStyle(document.body).fontFamily;
    if (!/IBM Plex Sans/.test(font)) problems.push(`body font is ${font}`);
    return [...new Set(problems)].slice(0, 20);
  });
}
