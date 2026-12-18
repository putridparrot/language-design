# Assets

- `package-icon.svg`: the icon of the PiperLang packages on nuget.org, the pipe operator `|>` in the website's colours.
- `package-icon.png`: what the packages embed (nuget.org takes PNG or JPEG, not SVG), rendered from the SVG at 256×256
  with a transparent background. After changing the SVG, render it again, for example with Edge (or Chrome) headless
  from a page holding the SVG:

  ```
  msedge --headless=new --hide-scrollbars --force-device-scale-factor=1 --default-background-color=00000000 --window-size=256,256 --screenshot=package-icon.png page.html
  ```
