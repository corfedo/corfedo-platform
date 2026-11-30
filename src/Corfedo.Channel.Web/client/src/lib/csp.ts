import { setNonce } from 'get-nonce';

/**
 * The document's CSP nonce for style elements inserted at runtime. The server writes a fresh one into every document
 * (Vite `html.cspNonce` meta tag) and lists it in `style-src`; the Vite dev server sends no CSP. The policy also allows
 * inline style elements and attributes, which Mermaid needs, through directives that current browsers apply instead of
 * `style-src`, so the nonce has no effect while they exist. Libraries that accept one still receive it, so the inline
 * allowance can be removed without client changes: CodeMirror through `EditorView.cspNonce`, Radix's scroll lock (react-style-singleton)
 * through get-nonce.
 */
export const cspNonce = document.querySelector<HTMLMetaElement>('meta[property="csp-nonce"]')?.nonce ?? '';
if (cspNonce) setNonce(cspNonce);
