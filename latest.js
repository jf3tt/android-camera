// Replaces the static release details in the page with the latest GitHub release.
// One anonymous request to api.github.com; if it fails, the static links stay.
(function () {
  "use strict";
  var api = "https://api.github.com/repos/jf3tt/android-camera/releases/latest";
  if (!window.fetch) return;

  function all(name) {
    return document.querySelectorAll('[data-rel="' + name + '"]');
  }
  function setText(name, text) {
    all(name).forEach(function (el) { el.textContent = text; });
  }
  function setHref(name, href) {
    all(name).forEach(function (el) { el.href = href; });
  }

  fetch(api, { headers: { Accept: "application/vnd.github+json" } })
    .then(function (r) { return r.ok ? r.json() : Promise.reject(r.status); })
    .then(function (rel) {
      var assets = rel.assets || [];
      var setup = assets.find(function (a) { return /-setup\.exe$/i.test(a.name); });
      if (!setup) return;
      var sha = assets.find(function (a) { return a.name === setup.name + ".sha256"; });
      var version = String(rel.tag_name || "").replace(/^v/i, "");
      if (version) setText("version", version);
      if (rel.published_at) {
        setText("date", new Date(rel.published_at).toLocaleDateString("en-GB", {
          day: "numeric", month: "long", year: "numeric"
        }));
      }
      setHref("setup", setup.browser_download_url);
      setText("file", setup.name);
      setText("size", Math.round(setup.size / 1048576) + " MB");
      if (sha) setHref("sha", sha.browser_download_url);
      if (rel.html_url) setHref("page", rel.html_url);
    })
    .catch(function () { /* keep the static fallback */ });
})();
