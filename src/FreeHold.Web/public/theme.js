// Applied before the page is drawn, so that it never flashes the other theme.
(function () {
  const saved = localStorage.getItem("freehold-theme");
  if (saved === "light" || saved === "dark") {
    document.documentElement.dataset.theme = saved;
  }
})();
