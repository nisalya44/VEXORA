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
