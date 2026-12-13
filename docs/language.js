(() => {
  'use strict';

  const key = 'remoteflash.language';

  function destination(href) {
    const url = new URL(href, location.href);
    url.search = location.search;
    url.hash = location.hash;
    if (url.searchParams.has('rf-lang')) url.searchParams.delete('rf-lang');
    return url;
  }

  // Only the root page negotiates language. Shared English URLs stay in English.
  if (document.documentElement.lang === 'zh-CN' &&
      new URL(location.href).searchParams.get('rf-lang') !== 'zh') {
    let saved;
    try {
      saved = localStorage.getItem(key);
    } catch { /* Storage may be blocked. */ }
    const preferred = navigator.languages?.[0] || navigator.language || '';
    if (saved === 'en' || (saved !== 'zh' && !/^zh(?:-|$)/i.test(preferred))) {
      location.replace(destination('en/'));
      return;
    }
  }

  function updateLink(link) {
    const url = destination(link.href);
    if (link.hreflang === 'zh-CN') url.searchParams.set('rf-lang', 'zh');
    link.href = url.href;
  }

  function updateLinks() {
    document.querySelectorAll('.languages a').forEach(updateLink);
  }

  document.addEventListener('click', (event) => {
    const link = event.target.closest('.languages a');
    if (!link) return;
    updateLink(link);
    try {
      localStorage.setItem(key, link.hreflang === 'en' ? 'en' : 'zh');
    } catch { /* Explicit language links work without storage. */ }
  });

  document.addEventListener('DOMContentLoaded', updateLinks);
  window.addEventListener('hashchange', updateLinks);
})();
