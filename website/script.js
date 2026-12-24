const c = window.VEXORA, base = `${c.repo}/releases/download/v${c.version}/`;
const files = { offline: "setup.exe", online: "online-setup.exe", portable: "portable.zip" };
const all = (s) => document.querySelectorAll(s);
all("[data-dl]").forEach(a => a.href = `${base}VEXORA-${c.version}-win-x64-${files[a.dataset.dl]}`);
all("[data-guide]").forEach(a => a.href = base + "VEXORA_User_Guide.pdf");
all("[data-version]").forEach(e => e.textContent = c.version);
all("[data-size]").forEach(e => e.textContent = `(${c.sizes[e.dataset.size]})`);

const box = document.getElementById("box");
all(".shot").forEach(b => b.onclick = () => {
  const img = box.querySelector("img");
  img.src = b.dataset.full; img.alt = b.querySelector("img").alt;
  box.showModal();
});
box.onclick = e => { if (e.target === box) box.close(); };

if ("IntersectionObserver" in window) {
  document.documentElement.classList.add("js");
  const io = new IntersectionObserver(list => list.forEach(e => {
    if (e.isIntersecting) { e.target.classList.add("in"); io.unobserve(e.target); }
  }));
  all(".reveal").forEach(e => io.observe(e));
}
addEventListener("scroll", () => {
  const max = document.documentElement.scrollHeight - innerHeight;
  document.getElementById("seek").style.transform = `scaleX(${max ? scrollY / max : 0})`;
}, { passive: true });

// Extra screenshots: save them as img/shot8.webp, .png or .jpg (up to shot20).
const gallery = document.querySelector(".gallery");
for (let n = 8; n <= 20; n++) {
  const b = document.createElement("button");
  b.className = "shot"; b.hidden = true; b.style.order = n;
  const img = new Image(), types = ["webp", "png", "jpg"];
  img.alt = `VEXORA screenshot ${n}`;
  const next = () => { const t = types.shift(); t ? img.src = `img/shot${n}.${t}` : b.remove(); };
  img.onload = () => { b.hidden = false; b.dataset.full = img.src; };
  img.onerror = next;
  b.onclick = () => {
    const big = box.querySelector("img");
    big.src = img.src; big.alt = img.alt; box.showModal();
  };
  b.append(img); if (gallery) { gallery.append(b); next(); }
}
all(".card").forEach(el => el.onpointermove = e => {
  const r = el.getBoundingClientRect();
  el.style.setProperty("--x", `${e.clientX - r.left}px`);
  el.style.setProperty("--y", `${e.clientY - r.top}px`);
});
addEventListener("scroll", () => document.querySelector(".screen")
  ?.style.setProperty("--tilt", Math.max(0, 14 - scrollY / 40)), { passive: true });

const toggle = document.getElementById("theme"), root = document.documentElement;
const label = () => toggle.textContent = root.dataset.theme === "light" ? "Dark mode" : "Light mode";
toggle.onclick = () => {
  root.dataset.theme = root.dataset.theme === "light" ? "dark" : "light";
  try { localStorage.theme = root.dataset.theme; } catch (e) {}
  label();
};
label();
