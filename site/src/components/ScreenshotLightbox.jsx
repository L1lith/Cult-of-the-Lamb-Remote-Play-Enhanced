import { createSignal, onCleanup, onMount, Show } from 'solid-js';

export default function ScreenshotLightbox(props) {
  const [open, setOpen] = createSignal(false);
  let triggerRef;
  let closeRef;

  const openViewer = () => {
    setOpen(true);
    document.body.classList.add('lightbox-open');
    queueMicrotask(() => closeRef?.focus());
  };

  const closeViewer = () => {
    setOpen(false);
    document.body.classList.remove('lightbox-open');
    triggerRef?.focus();
  };

  const onKeyDown = (event) => {
    if (event.key === 'Escape' && open()) closeViewer();
  };

  onMount(() => {
    window.addEventListener('keydown', onKeyDown);
  });

  onCleanup(() => {
    if (typeof window !== 'undefined') window.removeEventListener('keydown', onKeyDown);
    if (typeof document !== 'undefined') document.body.classList.remove('lightbox-open');
  });

  return (
    <>
      <button
        ref={triggerRef}
        type="button"
        class="screenshot-trigger"
        onClick={openViewer}
        aria-label="Open gameplay screenshot fullscreen"
      >
        <img
          src={props.src}
          alt={props.alt}
          width="1920"
          height="1080"
          decoding="async"
        />
      </button>

      <Show when={open()}>
        <div
          class="lightbox"
          role="dialog"
          aria-modal="true"
          aria-label="Gameplay screenshot"
          onClick={(event) => {
            if (event.currentTarget === event.target) closeViewer();
          }}
        >
          <button
            ref={closeRef}
            type="button"
            class="lightbox-close"
            onClick={closeViewer}
            aria-label="Close fullscreen screenshot"
          >
            <svg viewBox="0 0 24 24" width="22" height="22" aria-hidden="true">
              <path
                d="M5 5l14 14M19 5L5 19"
                fill="none"
                stroke="currentColor"
                stroke-width="2.4"
                stroke-linecap="round"
              />
            </svg>
          </button>
          <img class="lightbox-image" src={props.src} alt={props.alt} />
        </div>
      </Show>
    </>
  );
}
