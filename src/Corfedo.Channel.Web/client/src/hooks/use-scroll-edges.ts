import { useEffect, useRef } from 'react';

/**
 * Marks a scroll container with `data-more-above` and `data-more-below` while content lies beyond its top or bottom edge (the
 * `scroll-edges` utility draws a hairline at that edge). The marks follow scrolling, the container's size and changes to its content.
 */
export function useScrollEdges<T extends HTMLElement>() {
  const ref = useRef<T>(null);
  useEffect(() => {
    const element = ref.current;
    if (!element) return undefined;
    const update = () => {
      element.toggleAttribute('data-more-above', element.scrollTop > 1);
      element.toggleAttribute('data-more-below', element.scrollTop + element.clientHeight < element.scrollHeight - 1);
    };
    update();
    element.addEventListener('scroll', update, { passive: true });
    const resize = new ResizeObserver(update);
    resize.observe(element);
    const content = new MutationObserver(update);
    content.observe(element, { childList: true, subtree: true });
    return () => {
      element.removeEventListener('scroll', update);
      resize.disconnect();
      content.disconnect();
    };
  }, []);
  return ref;
}
