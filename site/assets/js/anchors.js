(function () {
  "use strict";

  var content = document.querySelector("main.content");
  if (!content) {
    return;
  }

  function slugify(text) {
    var slug = text
      .toLowerCase()
      .replace(/[^\p{L}\p{N}_\- ]+/gu, "")
      .replace(/ /g, "-")
      .replace(/^-+|-+$/g, "");
    return slug || "section";
  }

  function headingLabel(heading) {
    var clone = heading.cloneNode(true);
    clone.querySelectorAll(".heading-anchor").forEach(function (el) {
      el.remove();
    });
    return clone.textContent.replace(/\s+/g, " ").trim();
  }

  var used = Object.create(null);
  document.querySelectorAll("[id]").forEach(function (el) {
    used[el.id] = true;
  });

  function uniqueId(base) {
    var candidate = base;
    var n = 1;
    while (used[candidate]) {
      n += 1;
      candidate = base + "-" + n;
    }
    used[candidate] = true;
    return candidate;
  }

  var assignedFallback = false;
  content.querySelectorAll("h1, h2, h3, h4, h5, h6").forEach(function (heading) {
    if (!heading.id) {
      heading.id = uniqueId(slugify(headingLabel(heading)));
      assignedFallback = true;
    }

    var label = headingLabel(heading);
    var anchor = document.createElement("a");
    anchor.className = "heading-anchor";
    anchor.href = "#" + heading.id;
    anchor.setAttribute("aria-label", "Copy link to " + label);
    anchor.title = "Copy link to this section";

    var mark = document.createElement("span");
    mark.setAttribute("aria-hidden", "true");
    mark.textContent = "#";
    anchor.appendChild(mark);
    heading.appendChild(anchor);
  });

  var live = document.createElement("div");
  live.className = "sr-only";
  live.setAttribute("aria-live", "polite");
  live.setAttribute("aria-atomic", "true");
  document.body.appendChild(live);

  var copiedTimer = 0;
  var copyFailedMessage = "Could not copy. Copy the URL from the address bar";

  function showCopied(anchor) {
    document.querySelectorAll(".heading-anchor[data-copied]").forEach(function (el) {
      el.removeAttribute("data-copied");
    });
    anchor.setAttribute("data-copied", "true");
    live.textContent = "Copied";
    window.clearTimeout(copiedTimer);
    copiedTimer = window.setTimeout(function () {
      if (anchor.getAttribute("data-copied") === "true") {
        anchor.removeAttribute("data-copied");
      }
      if (live.textContent === "Copied") {
        live.textContent = "";
      }
    }, 1800);
  }

  function copyFailed() {
    document.querySelectorAll(".heading-anchor[data-copied]").forEach(function (el) {
      el.removeAttribute("data-copied");
    });
    live.textContent = copyFailedMessage;
    window.clearTimeout(copiedTimer);
    copiedTimer = window.setTimeout(function () {
      if (live.textContent === copyFailedMessage) {
        live.textContent = "";
      }
    }, 1800);
  }

  content.addEventListener("click", function (event) {
    var anchor = event.target.closest(".heading-anchor");
    if (!anchor) {
      return;
    }

    if (!navigator.clipboard || !navigator.clipboard.writeText) {
      copyFailed();
      return;
    }

    navigator.clipboard.writeText(anchor.href).then(function () {
      showCopied(anchor);
    }).catch(function () {
      copyFailed();
    });
  });

  if (assignedFallback && location.hash.length > 1) {
    var target = document.getElementById(decodeURIComponent(location.hash.slice(1)));
    if (target) {
      target.scrollIntoView();
    }
  }
})();
