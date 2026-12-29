// Theme picker: the pictures are all in the page; the buttons choose which one shows.
{
  for (const box of document.querySelectorAll(".themes")) {
    const pics = [...box.querySelectorAll(".dev")], buttons = [...box.querySelectorAll("button")];
    const show = (i) => { pics.forEach((p, n) => (p.hidden = n !== i)); buttons.forEach((b, n) => b.setAttribute("aria-pressed", n === i)); };
    buttons.forEach((b, i) => b.addEventListener("click", () => show(i)));
    show(0); box.classList.add("on");
  }
}
