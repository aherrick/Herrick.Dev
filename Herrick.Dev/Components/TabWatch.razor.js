// Tells the app when its tab comes to the front or goes to the back, and whether the user followed a link to somewhere else.
export function watch(tab) {
    let isFollowing = false;
    const click = event => { isFollowing = event.target.closest('a:not([href^="/"])') !== null; };
    const turn = () => {
        tab.invokeMethodAsync('Turn', !document.hidden, isFollowing);
        isFollowing = false;
    };
    document.addEventListener('click', click);
    // The other mouse buttons can open a link too.
    document.addEventListener('auxclick', click);
    document.addEventListener('visibilitychange', turn);
    turn();
}
