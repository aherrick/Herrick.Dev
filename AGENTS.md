# How the pages look

Herrick.Dev and [Herrick.AI](https://github.com/aherrick/Herrick.AI) share one style guide, `Herrick.Dev/wwwroot/herrick.css`. It has the top bar, cards, buttons, badges, bars, tables and lists, with notes on when to use each. Read it before you change a page.

Herrick.AI has a copy of it, `Herrick.AI.Desktop/Dashboard/herrick.css` in its own repository. That's normally the `Herrick.AI` folder beside the folder that this file is in.

- Build new features from those parts and colors. What only this app has, such as a chart, goes in `Herrick.Dev/wwwroot/app.css`.
- A change to a shared part is for both apps, even when you were only asked about this one. So don't restyle a shared part in this app's own styles. Change `herrick.css`, copy the file over Herrick.AI's, check the pages of both apps, and commit it in both. A test in each fails while the files differ.
- Something new that both apps could use goes in `herrick.css` as well, with a note on when to use it.
- The same goes for how a shared part works and what it says, such as a card's refresh icon and "Updated 1:18 PM". When that changes here, change it in Herrick.AI too.
- If Herrick.AI's repository isn't there, say what has to change in it.
- Look at every page you changed in light and dark, and 400 pixels wide.
