// Reuse the platform links in the menu for the primary download button.
(() => {
  'use strict';

  const ARCH_TIMEOUT = 2000;
  const RELEASE_TIMEOUT = 5000;
  const releases = 'https://github.com/zekexiao/remoteflash/releases';
  const packages = {
    windows: 'setup.exe',
    'macos-arm64': 'macos-arm64.zip',
    'macos-x64': 'macos-x64.zip',
    linux: 'linux-x64.tar.gz',
    android: 'arm64.apk',
  };
  const english = document.documentElement.lang === 'en';
  const primary = document.getElementById('download-primary');
  const primaryLabel = document.getElementById('download-primary-label');
  const status = document.getElementById('download-status');
  const menu = document.getElementById('download-menu');
  if (!primary || !primaryLabel || !status || !menu) return;

  const menuPanel = menu.querySelector('.download-menu-panel');
  if (!menuPanel) return;

  const links = new Map();
  menu.querySelectorAll('a[data-download]').forEach((link) => {
    links.set(link.dataset.download, link);
  });

  const platform = detectPlatform();
  let selected = platform;
  let release;

  async function latestRelease() {
    const response = await fetch('https://api.github.com/repos/zekexiao/remoteflash/releases/latest');
    if (!response.ok) return null;
    const { tag_name: tag, assets, draft, prerelease } = await response.json();
    if (draft || prerelease || typeof tag !== 'string' || !Array.isArray(assets) ||
        !/^v?\d+\.\d+\.\d+$/.test(tag)) return null;

    const version = tag.replace(/^v/, '');
    const downloads = new Map();
    for (const [key, suffix] of Object.entries(packages)) {
      for (const name of [`remoteflash-${version}-${suffix}`, `remoteflash-${suffix}`]) {
        const asset = assets.find((item) => item?.name === name && item.state === 'uploaded' &&
          item.browser_download_url === `${releases}/download/${tag}/${name}`);
        if (asset) {
          downloads.set(key, asset.browser_download_url);
          break;
        }
      }
    }
    return { tag, downloads };
  }

  function detectPlatform() {
    const data = navigator.userAgentData;
    const dataPlatform = data && typeof data.platform === 'string'
      ? data.platform.trim().toLowerCase()
      : '';

    // When Client Hints report a platform, it is authoritative. Unknown
    // values stay unknown and are never overridden by the UA string.
    if (dataPlatform) {
      if (dataPlatform === 'windows') return 'windows';
      if (dataPlatform === 'macos') return 'macos';
      if (dataPlatform === 'linux') return 'linux';
      if (dataPlatform === 'android') return 'android';
      return null;
    }

    const ua = typeof navigator.userAgent === 'string' ? navigator.userAgent : '';
    const touchPoints = typeof navigator.maxTouchPoints === 'number' ? navigator.maxTouchPoints : 0;

    // iPadOS may send a desktop macOS UA and has no Client Hints.
    if (/iphone|ipad|ipod/i.test(ua) ||
        (navigator.platform === 'MacIntel' && touchPoints > 1)) return null;

    // ChromeOS is not a Linux distribution for our packages. Keep the token
    // case-sensitive so "Microsoft" in a UA is not mistaken for "CrOS".
    if (/CrOS/.test(ua)) return null;

    // Android UAs also contain "Linux", so test Android first.
    if (/android/i.test(ua)) return 'android';
    if (/windows/i.test(ua)) return 'windows';
    if (/macintosh|mac os x/i.test(ua)) return 'macos';
    if (/linux/i.test(ua)) return 'linux';
    return null;
  }

  // User-Agent Client Hints are the only reliable architecture source here.
  // UA strings are never parsed for "Intel" or "ARM"; without an answer macOS
  // asks the user to choose instead of guessing.
  function detectMacArchitecture() {
    const data = navigator.userAgentData;
    if (!data || typeof data.getHighEntropyValues !== 'function') return Promise.resolve(null);

    let query;
    try {
      query = Promise.resolve(data.getHighEntropyValues(['architecture']));
    } catch {
      return Promise.resolve(null);
    }

    query = query
      .then((values) => {
        const arch = values && typeof values.architecture === 'string' ? values.architecture : '';
        if (arch === 'arm' || arch === 'arm64') return 'arm64';
        if (arch === 'x86' || arch === 'x86_64') return 'x64';
        return null;
      })
      .catch(() => null);

    return withTimeout(query, ARCH_TIMEOUT);
  }

  function withTimeout(promise, milliseconds) {
    let timer;
    const timeout = new Promise((resolve) => {
      timer = setTimeout(() => resolve(null), milliseconds);
    });
    return Promise.race([promise, timeout]).finally(() => clearTimeout(timer));
  }

  function updatePrimary() {
    const link = links.get(selected);
    primary.removeEventListener('click', openMenuWithFocus);
    if (!release?.downloads.size || (link && !release.downloads.has(selected)) ||
        (selected === 'macos' && !release.downloads.has('macos-arm64') &&
         !release.downloads.has('macos-x64'))) {
      primary.href = `${releases}/latest`;
      primaryLabel.textContent = english ? 'View latest release' : '查看最新正式版';
      const message = release === undefined
        ? (english ? 'Checking for the latest release…' : '正在查询最新正式版…')
        : (english ? 'Choose a download on GitHub.' : '请前往 GitHub 选择安装包');
      status.textContent = release ? `${release.tag} · ${message}` : message;
      return;
    }
    if (link) {
      primary.href = link.href;
      primaryLabel.textContent = `${english ? 'Download' : '下载'} ${link.textContent}`;
      status.textContent = `${release.tag} · ${link.textContent}`;
      return;
    }

    if (platform === 'macos') {
      primaryLabel.textContent = english ? 'Choose a macOS download' : '选择 macOS 安装包';
      status.textContent = `${release.tag} · ${english ? 'Choose your Mac’s chip.' : '请选择 Mac 芯片'}`;
    } else {
      primaryLabel.textContent = english ? 'Choose a download' : '选择安装包';
      status.textContent = `${release.tag} · ${english ? 'Choose your platform.' : '请手动选择平台'}`;
    }
    primary.addEventListener('click', openMenuWithFocus);
  }

  // Keep the panel inside the viewport: open below unless there is more room
  // above the split control. The CSS max-height still caps very tall menus.
  function positionMenu() {
    menu.classList.remove('is-drop-up');
    menuPanel.style.removeProperty('max-block-size');
    if (!menu.open) return;

    const menuRect = menu.getBoundingClientRect();
    const panelHeight = menuPanel.offsetHeight;
    const viewportHeight = window.innerHeight || document.documentElement.clientHeight || 0;
    const below = Math.max(0, viewportHeight - menuRect.bottom - 8);
    const above = Math.max(0, menuRect.top - 8);
    if (panelHeight <= below) return;

    // Prefer scrolling below when there is a usable amount of room, and only
    // flip above the split control when the space below is very short.
    if (below >= 160) {
      menuPanel.style.maxBlockSize = `${Math.floor(below)}px`;
      return;
    }

    if (above > below) {
      menu.classList.add('is-drop-up');
      if (panelHeight > above) {
        menuPanel.style.maxBlockSize = `${Math.max(80, Math.floor(above))}px`;
      }
      return;
    }

    menuPanel.style.maxBlockSize = `${Math.max(80, Math.floor(below))}px`;
  }

  function openMenuWithFocus(event) {
    event.preventDefault();
    menu.open = true;
    positionMenu();
    const target = links.get(platform === 'macos' ? 'macos-arm64' : 'windows');
    if (target) target.focus();
  }

  menu.querySelectorAll('a').forEach((link) => {
    link.addEventListener('click', () => {
      menu.open = false;
    });
  });

  menu.addEventListener('toggle', positionMenu);

  window.addEventListener('resize', () => {
    if (menu.open) positionMenu();
  });

  document.addEventListener('click', (event) => {
    if (!menu.open) return;
    const target = event.target;
    if (menu.contains(target) || primary.contains(target)) return;
    menu.open = false;
  });

  document.addEventListener('keydown', (event) => {
    if (event.key !== 'Escape' || !menu.open) return;
    event.preventDefault();
    menu.open = false;
    const summary = menu.querySelector('summary');
    if (summary) summary.focus();
  });

  updatePrimary();
  withTimeout(latestRelease().catch(() => null), RELEASE_TIMEOUT).then((result) => {
    release = result;
    for (const [key, link] of links) {
      const url = release?.downloads.get(key);
      if (url) link.href = url;
      else link.textContent += english ? ' (GitHub)' : '（GitHub）';
    }
    updatePrimary();
    if (menu.open) positionMenu();
  });
  if (platform === 'macos') {
    detectMacArchitecture().then((arch) => {
      if (arch) {
        selected = `macos-${arch}`;
        updatePrimary();
      }
    });
  }
})();
