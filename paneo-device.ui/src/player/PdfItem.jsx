import { useEffect, useRef, useState } from "react";
import * as pdfjs from "pdfjs-dist";
import workerUrl from "pdfjs-dist/build/pdf.worker.min.mjs?url";

pdfjs.GlobalWorkerOptions.workerSrc = workerUrl;

// Renders one page onto a canvas; CSS object-fit does contain / cover / stretch.
export default function PdfItem({ url, fit, pageSeconds, onError }) {
    const canvas = useRef(null);
    const [doc, setDoc] = useState(null);
    const [page, setPage] = useState(1);
    const failed = useRef(onError);
    useEffect(() => {
        failed.current = onError;
    });

    useEffect(() => {
        let stopped = false;
        const task = pdfjs.getDocument({ url });
        task.promise.then(
            (loaded) => !stopped && setDoc(loaded),
            () => !stopped && failed.current(),
        );
        return () => {
            stopped = true;
            task.destroy();
        };
    }, [url]);

    useEffect(() => {
        if (!doc || !pageSeconds || doc.numPages < 2) return undefined;
        const timer = setInterval(() => setPage((p) => (p % doc.numPages) + 1), pageSeconds * 1000);
        return () => clearInterval(timer);
    }, [doc, pageSeconds]);

    useEffect(() => {
        if (!doc) return undefined;
        let stopped = false;
        let render;
        doc.getPage(page).then((pdfPage) => {
            if (stopped || !canvas.current) return;
            const target = canvas.current;
            const size = pdfPage.getViewport({ scale: 1 });
            const zone = target.parentElement;
            const scale = Math.max(zone.clientWidth / size.width, zone.clientHeight / size.height) * window.devicePixelRatio;
            const viewport = pdfPage.getViewport({ scale });
            target.width = Math.ceil(viewport.width);
            target.height = Math.ceil(viewport.height);
            render = pdfPage.render({ canvas: target, viewport });
            render.promise.catch(() => {}); // cancelled when the page turns
        });
        return () => {
            stopped = true;
            render?.cancel();
        };
    }, [doc, page]);

    return <canvas ref={canvas} style={{ objectFit: fit }} />;
}
