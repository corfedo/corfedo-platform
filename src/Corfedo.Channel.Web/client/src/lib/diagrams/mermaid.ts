import type { Mermaid } from 'mermaid';

/**
 * Sources above `characters` or renders slower than `milliseconds` show their source instead of a diagram inline; they can
 * still be rendered without limits in fullscreen.
 */
export const diagramLimits = { characters: 50_000, milliseconds: 2_000 };

/** Inline diagrams fit within this share of the window's height, but never less than `min` pixels. */
export const inlineHeight = { share: 0.75, min: 480 };
/** The space a fitted diagram keeps around it, in pixels. */
export const fitPadding = { x: 16, y: 32 };
export const zoomLimits = { min: 0.1, max: 4 };

/**
 * The scale and viewport height that fit a diagram of `size` into a viewport `width` wide: within `height` in fullscreen,
 * or inline within `inlineHeight` of `windowHeight`, where the viewport shrinks to the fitted diagram. A diagram is never
 * enlarged beyond its natural size.
 */
export function fitDiagram(size: { width: number; height: number }, width: number, bound: { fill: number } | { windowHeight: number }) {
  const limit = 'fill' in bound ? bound.fill : Math.max(inlineHeight.min, Math.round(bound.windowHeight * inlineHeight.share));
  const scale = Math.max(zoomLimits.min, Math.min(1, (width - 2 * fitPadding.x) / size.width, (limit - 2 * fitPadding.y) / size.height));
  return { scale, height: 'fill' in bound ? bound.fill : Math.ceil(size.height * scale + 2 * fitPadding.y) };
}

export class DiagramTooLarge extends Error {}

/**
 * A rendered diagram, ready to mount any number of times. `markup` is standalone SVG XML for download.
 *
 * Mermaid's output is parsed in an inert document and its links and event handlers are removed. Each copy is mounted in an
 * open shadow root of its container, so Mermaid's stylesheet (scoped by diagram ID, but with broad rules) and the page's
 * styles do not reach each other.
 */
export type RenderedDiagram = { id: string; markup: string; mount: (container: HTMLElement) => SVGSVGElement };

/**
 * Styles of a mounted diagram. The reset repeats the page's preflight, under which Mermaid measured the labels; nodes and
 * clusters get rounded corners, and hovered, focused and selected nodes are marked. A selected node gets a tinted fill
 * and its selection ring (`addSelectionRings`); a focused node's own border becomes the focus colour. A sequence message
 * is marked through its box (`addMessageBoxes`), never its arrow. Mermaid's rules are scoped by diagram ID, so overrides
 * need `!important` (and the ring's repeated class to outrank them); the container has `data-dragging` while the diagram
 * is being panned.
 */
const mountedRules = `
*, ::before, ::after { box-sizing: border-box; margin: 0; padding: 0; border: 0 solid; }
svg { display: block; overflow: visible; }
:is(.node > rect.label-container, .cluster > rect, .selection-ring > rect.label-container, mask rect.label-container) { rx: 6px; ry: 6px; }
.cluster > rect { fill: color-mix(in oklab, var(--muted) 40%, var(--card)) !important; }
.node[role="button"] { cursor: pointer; outline: none; }
:host([data-dragging]) .node { cursor: grabbing !important; }
.message-box { fill: transparent; stroke: none; }
.node[role="button"]:hover :is(rect, polygon, circle, ellipse, path):not(.label *, [data-et="message"], .selection-ring *) {
  fill: color-mix(in oklab, var(--muted), var(--foreground) 6%) !important; }
.node[role="button"][aria-pressed="true"] :is(rect, polygon, circle, ellipse, path):not(.label *, [data-et="message"], .selection-ring *) {
  fill: color-mix(in oklab, var(--primary) var(--selected-node-fill), var(--muted)) !important;
  stroke: var(--corfedo-outline) !important; stroke-width: 1px !important; }
.node:focus-visible :is(rect, polygon, circle, ellipse, path):not(.label *, [data-et="message"], .selection-ring *) {
  stroke: var(--ring) !important; stroke-width: 2px !important; }
.node > .selection-ring { display: none; }
.node[aria-pressed="true"] > .selection-ring { display: inline; }
.selection-ring.selection-ring > * { fill: none !important; stroke: url(#corfedo-accent) !important; filter: none !important;
  stroke-width: calc(2 * (var(--ring-gap) + var(--accent-ring-width))) !important; stroke-linejoin: round !important; }
mask.selection-ring-mask > * { filter: none !important; stroke-linejoin: round !important; }
mask.selection-ring-mask > .band { fill: none !important; stroke: white !important;
  stroke-width: calc(2 * (var(--ring-gap) + var(--accent-ring-width))) !important; }
mask.selection-ring-mask > .cut { fill: black !important; stroke: black !important; stroke-width: calc(2 * var(--ring-gap)) !important; }
#corfedo-accent > :first-child { stop-color: var(--accent-start); }
#corfedo-accent > :last-child { stop-color: var(--accent-end); }
:host { --ring-gap: 4px; }
`;
let mountedSheet: CSSStyleSheet | undefined;
const mountedStyles = () => {
  if (!mountedSheet) {
    mountedSheet = new CSSStyleSheet();
    mountedSheet.replaceSync(mountedRules);
  }
  return mountedSheet;
};

const svgNamespace = 'http://www.w3.org/2000/svg';

/**
 * Marks a sequence diagram's selectable parts as nodes, as Mermaid does for flowchart nodes: each actor box (top and bottom)
 * and each message, whose label and arrow (a line, or a path for a message to the same actor) are grouped into one
 * `.node.message`. Other diagram types are unchanged.
 */
export function markSequenceNodes(svg: SVGSVGElement) {
  if (svg.getAttribute('aria-roledescription') !== 'sequence') return;
  const actors = new Set<Element>([...svg.querySelectorAll('g[data-et="participant"], g.actor-man')]);
  for (const box of svg.querySelectorAll('rect.actor-bottom')) if (box.parentElement) actors.add(box.parentElement);
  for (const actor of actors) actor.classList.add('node');
  for (const arrow of svg.querySelectorAll(':is(line, path)[data-et="message"]')) {
    const label = arrow.previousElementSibling;
    const group = svg.ownerDocument.createElementNS(svgNamespace, 'g');
    group.classList.add('node', 'message');
    arrow.replaceWith(group);
    if (label?.matches('text.messageText')) group.append(label);
    group.append(arrow);
  }
}
const nodeShapes = ':is(rect, polygon, circle, ellipse, path):not(.label *, [data-et="message"])';

/** The space a message box keeps around a message's label and arrow, in diagram units. */
const messagePadding = { x: 8, y: 4 };

/**
 * Gives each message of a mounted sequence diagram a box around its label and arrow: the message's shape, which takes
 * the hover, selection and focus marks of a node and the pointer anywhere inside it, so a thin arrow need not be hit.
 */
function addMessageBoxes(svg: SVGSVGElement) {
  for (const message of svg.querySelectorAll<SVGGElement>('.node.message')) {
    const { x, y, width, height } = message.getBBox();
    const box = document.createElementNS(svgNamespace, 'rect');
    for (const [key, value] of Object.entries({
      class: 'message-box',
      rx: '6',
      ry: '6',
      x: x - messagePadding.x,
      y: y - messagePadding.y,
      width: width + 2 * messagePadding.x,
      height: height + 2 * messagePadding.y,
    }))
      box.setAttribute(key, String(value));
    message.prepend(box);
  }
}

/**
 * Gives each node of a mounted diagram a selection ring, shown while the node has `aria-pressed="true"`: a band in the
 * accent gradient a fixed gap outside the node's shape. The band is the node's shapes stroked wide and masked to the
 * outer part of the stroke, so it follows any shape (rectangles, diamonds, circles, stadiums). The ring is drawn in
 * diagram units and scales with the diagram's zoom. IDs only need to be unique within the diagram's shadow root.
 */
export function addSelectionRings(svg: SVGSVGElement) {
  const element = <K extends keyof SVGElementTagNameMap>(name: K, attributes: Record<string, string> = {}) => {
    const created = document.createElementNS(svgNamespace, name);
    for (const [key, value] of Object.entries(attributes)) created.setAttribute(key, value);
    return created;
  };
  const defs = element('defs');
  const gradient = element('linearGradient', { id: 'corfedo-accent', x1: '0', y1: '0', x2: '1', y2: '1' });
  gradient.append(element('stop', { offset: '0' }), element('stop', { offset: '1' }));
  defs.append(gradient);
  svg.prepend(defs);
  svg.querySelectorAll<SVGGElement>('.node').forEach((node, index) => {
    const shapes = [...node.querySelectorAll<SVGGraphicsElement>(nodeShapes)];
    const toNode = node.getCTM()?.inverse();
    if (!shapes.length || !toNode) return;
    // Shapes can sit in nested groups, so each copy carries its transform relative to the node.
    const copy = (shape: SVGGraphicsElement, className: string) => {
      const clone = shape.cloneNode(false) as SVGGraphicsElement;
      for (const name of ['id', 'style', 'filter', 'transform']) clone.removeAttribute(name);
      clone.classList.add(className);
      const matrix = shape.getCTM() && toNode.multiply(shape.getCTM()!);
      if (matrix) clone.setAttribute('transform', `matrix(${matrix.a} ${matrix.b} ${matrix.c} ${matrix.d} ${matrix.e} ${matrix.f})`);
      return clone;
    };
    const mask = element('mask', {
      id: `corfedo-ring-mask-${index}`,
      class: 'selection-ring-mask',
      maskUnits: 'userSpaceOnUse',
      x: '-100000',
      y: '-100000',
      width: '200000',
      height: '200000',
    });
    mask.append(...shapes.map((shape) => copy(shape, 'band')), ...shapes.map((shape) => copy(shape, 'cut')));
    defs.append(mask);
    const ring = element('g', { class: 'selection-ring', mask: `url(#${mask.id})`, 'aria-hidden': 'true' });
    ring.append(...shapes.map((shape) => copy(shape, 'ring')));
    node.prepend(ring);
  });
}

let loader: Promise<Mermaid> | undefined;
const load = () => (loader ??= import('mermaid').then((module) => module.default));
let sequence = 0;

/** Mermaid derives shades from concrete colors, so the brand tokens are read as values for the active theme. */
function themeVariables(dark: boolean) {
  const style = getComputedStyle(document.documentElement);
  const token = (name: string) => style.getPropertyValue(`--corfedo-${name}`).trim();
  const [surface, container, text, muted, border, faint] = [
    'surface',
    'surface-container',
    'on-surface',
    'on-surface-variant',
    'outline',
    'outline-variant',
  ].map(token);
  const [note, noteText] = [token('secondary-container'), token('on-secondary-container')];
  return {
    darkMode: dark,
    fontFamily: '"Inter Variable", ui-sans-serif, system-ui, sans-serif',
    fontSize: '13px',
    background: surface,
    mainBkg: container,
    primaryColor: container,
    primaryTextColor: text,
    textColor: text,
    titleColor: text,
    primaryBorderColor: border,
    nodeBorder: border,
    lineColor: muted,
    secondaryColor: note,
    tertiaryColor: surface,
    clusterBkg: surface,
    clusterBorder: faint,
    edgeLabelBackground: surface,
    dropShadow: `drop-shadow(0 1px 2px rgb(0 0 0 / ${dark ? 0.45 : 0.12}))`,
    // Sequence diagrams and notes in every diagram type.
    actorBkg: container,
    actorBorder: border,
    actorTextColor: text,
    actorLineColor: faint,
    signalColor: muted,
    signalTextColor: text,
    labelBoxBkgColor: container,
    labelBoxBorderColor: border,
    labelTextColor: text,
    loopTextColor: text,
    activationBkgColor: note,
    activationBorderColor: border,
    sequenceNumberColor: surface,
    noteBkgColor: note,
    noteBorderColor: faint,
    noteTextColor: noteText,
  };
}

function withTimeout<T>(work: Promise<T>): Promise<T> {
  let timer: number | undefined;
  const timeout = new Promise<never>((_, reject) => {
    timer = window.setTimeout(() => reject(new DiagramTooLarge()), diagramLimits.milliseconds);
  });
  return Promise.race([work, timeout]).finally(() => window.clearTimeout(timer));
}

// Mermaid lays each diagram out in the document before returning its SVG; a fixed, hidden host keeps that layout out of the page's
// scroll height, where it would show a scrollbar for a moment on a short window.
let layoutHost: HTMLElement | undefined;
function host() {
  if (!layoutHost?.isConnected) {
    layoutHost = document.createElement('div');
    layoutHost.setAttribute('aria-hidden', 'true');
    Object.assign(layoutHost.style, {
      position: 'fixed',
      inset: '0',
      overflow: 'hidden',
      visibility: 'hidden',
      pointerEvents: 'none',
      zIndex: '-1',
    });
    document.body.append(layoutHost);
  }
  return layoutHost;
}

/**
 * Renders Mermaid `source` with the application theme; throws Mermaid's parse error, or `DiagramTooLarge` unless `unlimited`
 * renders beyond `diagramLimits`.
 */
export async function renderDiagram(source: string, dark: boolean, unlimited = false): Promise<RenderedDiagram> {
  if (!unlimited && source.length > diagramLimits.characters) throw new DiagramTooLarge();
  const mermaid = await load();
  // Diagram directives cannot override these keys (Mermaid's default `secure` list covers the security settings).
  mermaid.initialize({
    startOnLoad: false,
    securityLevel: 'strict',
    theme: 'base',
    themeVariables: themeVariables(dark),
    flowchart: { padding: 12, nodeSpacing: 36, rankSpacing: 44 },
    maxTextSize: unlimited ? Math.max(source.length, diagramLimits.characters) : diagramLimits.characters,
    suppressErrorRendering: true,
  });
  const id = `corfedo-diagram-${++sequence}`;
  const rendering = mermaid.render(id, source, host());
  const { svg } = await (unlimited ? rendering : withTimeout(rendering));

  const root = new DOMParser().parseFromString(svg, 'text/html').querySelector('svg');
  if (!root) throw new Error('The diagram produced no SVG.');
  // Links become plain groups that keep their position and classes.
  for (const link of root.querySelectorAll('a')) {
    const group = document.createElementNS('http://www.w3.org/2000/svg', 'g');
    for (const { name, value } of link.attributes)
      if (!name.endsWith('href') && name !== 'target' && name !== 'rel') group.setAttribute(name, value);
    group.append(...link.childNodes);
    link.replaceWith(group);
  }
  for (const element of root.querySelectorAll('*'))
    for (const { name, value } of [...element.attributes])
      if (name.startsWith('on') || (name.endsWith('href') && !value.startsWith('#'))) element.removeAttribute(name);
  const markup = new XMLSerializer().serializeToString(root);
  markSequenceNodes(root as SVGSVGElement);

  return {
    id,
    markup,
    mount: (container) => {
      const shadow = container.shadowRoot ?? container.attachShadow({ mode: 'open' });
      shadow.adoptedStyleSheets = [mountedStyles()];
      const mounted = document.importNode(root, true);
      shadow.replaceChildren(mounted);
      addMessageBoxes(mounted as SVGSVGElement);
      return mounted;
    },
  };
}
