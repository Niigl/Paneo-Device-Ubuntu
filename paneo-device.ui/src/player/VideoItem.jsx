import { useEffect, useRef } from "react";

// Plays with sound. A browser that does not allow that without a user action (no kiosk flag
// --autoplay-policy=no-user-gesture-required) starts muted; a click on the page turns the sound on.
export default function VideoItem({ url, fit, loop, onEnded, onError }) {
    const video = useRef(null);

    useEffect(() => {
        const element = video.current;
        element.muted = false;
        element.play().catch((error) => {
            if (error.name !== "NotAllowedError") return;
            element.muted = true;
            element.play().catch(() => {});
        });

        const unmute = () => {
            element.muted = false;
        };
        window.addEventListener("pointerdown", unmute);
        return () => window.removeEventListener("pointerdown", unmute);
    }, [url]);

    return (
        <video
            ref={video}
            src={url}
            style={{ objectFit: fit }}
            playsInline
            loop={loop}
            onEnded={onEnded}
            onError={onError}
        />
    );
}
