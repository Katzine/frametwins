"use strict";
// Illustrative examples only. No media, settings or scan data are read.
const master = {name:"Alpine lake.mp4", duration:"04:12", quality:"4K · 24.8 Mb/s"};
const examples = [
  {
    label:"Shared footage", time:"01:26 – 02:14",
    file:{name:"Lake clip.mov",duration:"00:48",quality:"1080p · 8.2 Mb/s",grade:true},
    note:"All 48 seconds of the clip appear in the longer video."
  },
  {
    label:"Re-encoded copy", time:"00:00 – 04:12",
    file:{name:"Lake export.mkv",duration:"04:12",quality:"720p · 4.6 Mb/s",grade:true},
    note:"The pictures line up. The resolution, bitrate and color differ."
  },
  {
    label:"Exact copy", time:"00:00 – 04:12",
    file:{name:"Lake backup.mp4",duration:"04:12",quality:master.quality},
    note:"The names differ, but both files have the same SHA-256 hash."
  }
];
const cards = document.querySelectorAll(".copy");
const get = id => document.getElementById(id);
const choices = examples.map(() => false);
let index = 0;
function showExample() {
  const current = examples[index];
  const files = choices[index] ? [current.file, master] : [master, current.file];
  cards.forEach((card,i) => {
    const file = files[i];
    card.querySelector("h3").textContent = file.name;
    card.querySelector("p").textContent = file.quality;
    card.querySelector(".duration").textContent = file.duration;
    const image = card.querySelector("img");
    image.classList.toggle("grade", !!file.grade);
    image.alt = file.grade ? "Mountain lake in cooler tones" : "Sunset on a mountain lake";
  });
  get("count").textContent = (index+1) + " / " + examples.length;
  get("kind").textContent = current.label;
  get("timestamps").textContent = current.time;
  const bar = document.querySelector(".timeline span");
  bar.style.left = index === 0 ? (86/252*100) + "%" : "0";
  bar.style.width = index === 0 ? (48/252*100) + "%" : "100%";
  get("explanation").textContent = current.note;
  get("choose").setAttribute("aria-label","Keep this copy, " + files[1].name);
  get("announce").textContent = current.label + ". Keeping " + files[0].name + ". " + current.note;
}
get("choose").onclick = () => {
  choices[index] = !choices[index];
  showExample();
};
function step(offset) {
  index = (index + offset + examples.length) % examples.length;
  showExample();
}
get("next").onclick = () => step(1);
get("prev").onclick = () => step(-1);
showExample();
get("choose").disabled = false;
document.querySelector(".controls").hidden = false;
