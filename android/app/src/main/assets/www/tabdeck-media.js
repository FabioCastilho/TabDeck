/* TabDeck: the media widget follows the shape of its cover. A video's thumbnail (YouTube in the browser, say) is wide,
   so the cover frame turns 16:9 instead of cropping it to a square; and any cover also shows, very faint, behind the
   whole card. Nothing tells the panel that a player is a video, so the picture's own proportions decide.
   Not part of PhoneBox: own file, loaded by one line in index.html. Plain script for Chromium 83. */
(function () {
  function sync(img) {
    var card = img && img.closest && img.closest('.w-media');
    if (!card) return;
    var on = img.classList.contains('on') && img.naturalWidth > 0 && img.naturalHeight > 0;
    card.classList.toggle('td-art-wide', on && img.naturalWidth / img.naturalHeight > 1.3);
    card.classList.toggle('td-art-bg', on);
    if (on) card.style.setProperty('--td-art', 'url("' + (img.currentSrc || img.src).replace(/["\\]/g, encodeURIComponent) + '")');
    else card.style.removeProperty('--td-art');
  }
  function isArt(t) { return t && t.tagName === 'IMG' && t.classList.contains('art'); }
  // the widget marks a shown cover with the class "on" (and takes it off when there is none): follow that
  new MutationObserver(function (list) {
    for (var i = 0; i < list.length; i++) if (isArt(list[i].target)) sync(list[i].target);
  }).observe(document.documentElement, { subtree: true, attributes: true, attributeFilter: ['class'] });
  document.addEventListener('load', function (e) {
    var img = e.target; // read now: the event's target is gone once it has been dispatched
    if (isArt(img)) setTimeout(function () { sync(img); }, 0);
  }, true);
})();
