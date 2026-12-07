(() => {
    'use strict';

    const fontUrl = new URL('../fonts/Vazir/Vazirmatn[wght].woff2', document.currentScript.src);
    let fontReady;

    function workbook(report) {
        const { utils } = XLSX;
        const book = utils.book_new();
        book.Workbook = { Views: [{ RTL: true }] };

        for (const { name, headers, rows, footer } of report.tables) {
            const sheet = utils.aoa_to_sheet([headers, ...rows, ...(footer ? [footer] : [])]);
            sheet['!cols'] = headers.map(header => ({ wch: Math.max(12, header.length + 4) }));
            for (const row of [...rows, ...(footer ? [footer] : [])]) {
                row.forEach((value, index) => {
                    const column = sheet['!cols'][index];
                    column.wch = Math.min(64, Math.max(column.wch, String(value ?? '').length + 4));
                });
            }
            if (rows.length) {
                sheet['!autofilter'] = {
                    ref: utils.encode_range({ s: { r: 0, c: 0 }, e: { r: rows.length, c: headers.length - 1 } })
                };
            }
            utils.book_append_sheet(book, sheet, name);
        }

        const details = utils.aoa_to_sheet([[report.title], ...report.items.map(({ label, value }) => [label, value])]);
        details['!cols'] = [{ wch: 36 }, { wch: 70 }];
        details['!merges'] = [utils.decode_range('A1:B1')];
        utils.book_append_sheet(book, details, 'مشخصات گزارش');
        return book;
    }

    function wrap(ctx, value, width) {
        const lines = [];
        for (const paragraph of String(value ?? '').split(/\r?\n/)) {
            let line = '';
            for (const word of paragraph.split(/\s+/)) {
                const next = line ? line + ' ' + word : word;
                if (line && ctx.measureText(next).width > width) {
                    lines.push(line);
                    line = word;
                } else {
                    line = next;
                }
            }
            lines.push(line);
        }
        return lines;
    }

    async function pdf(report) {
        // Canvas uses the browser's Persian shaping and bidirectional text layout.
        fontReady ??= new FontFace('ReportVazir', 'url("' + fontUrl.href + '")', { weight: '100 900' })
            .load().then(font => document.fonts.add(font));
        await fontReady;

        const landscape = report.tables.some(table => table.headers.length >= 7);
        const width = landscape ? 841.89 : 595.28;
        const height = landscape ? 595.28 : 841.89;
        const margin = 30;
        const tableWidth = width - 2 * margin;
        const bottom = height - 52;
        const scale = 2.5;
        const canvas = document.createElement('canvas');
        canvas.width = Math.ceil(width * scale);
        canvas.height = Math.ceil(height * scale);
        const ctx = canvas.getContext('2d');
        ctx.scale(scale, scale);
        ctx.direction = 'rtl';
        ctx.textBaseline = 'middle';
        const pages = [];
        let y;

        function text(value, x, top, maxWidth, size = 10, bold = false) {
            const label = String(value ?? '');
            ctx.font = (bold ? '700 ' : '400 ') + size + 'px ReportVazir';
            ctx.textAlign = 'right';
            ctx.direction = /[\p{Script=Arabic}]/u.test(label) ? 'rtl' : 'ltr';
            ctx.fillText(label, x, top, maxWidth);
        }

        function startPage() {
            ctx.fillStyle = '#fff';
            ctx.fillRect(0, 0, width + 1, height + 1);
            ctx.fillStyle = '#123456';
            text(report.title, width - margin, 39, tableWidth, 18, true);
            y = 61;
            for (const { label, value } of report.items) {
                ctx.font = '400 10px ReportVazir';
                for (const line of wrap(ctx, label + ' — ' + value, tableWidth)) {
                    text(line, width - margin, y, tableWidth);
                    y += 15;
                }
            }
            y += 13;
        }

        function finishPage() {
            ctx.fillStyle = '#475569';
            text('صفحه ' + (pages.length + 1).toLocaleString('fa-IR'), width - margin, height - 28, tableWidth);
            pages.push({ image: canvas.toDataURL('image/png'), width, height,
                ...(pages.length ? { pageBreak: 'before' } : {}) });
        }

        startPage();
        for (const { name, headers, rows, footer } of report.tables) {
            const weights = headers.map(label => {
                if (label === 'ردیف') return footer ? 0.7 : 0.48;
                if (label.includes('تاریخ')) return 1.35;
                return 1;
            });
            const totalWeight = weights.reduce((sum, weight) => sum + weight, 0);
            const widths = weights.map(weight => weight * tableWidth / totalWeight);

            function measure(values, bold) {
                ctx.font = (bold ? '700 ' : '400 ') + '10px ReportVazir';
                const lines = values.map((value, index) => wrap(ctx, value, widths[index] - 14));
                return { lines, height: 10 + Math.max(...lines.map(cell => cell.length)) * 14 };
            }

            function draw(row, background, bold = false) {
                let right = width - margin;
                row.lines.forEach((lines, index) => {
                    const cellWidth = widths[index];
                    ctx.fillStyle = background;
                    ctx.fillRect(right - cellWidth, y, cellWidth, row.height);
                    ctx.strokeStyle = '#cbd5e1';
                    ctx.lineWidth = 0.5;
                    ctx.strokeRect(right - cellWidth, y, cellWidth, row.height);
                    ctx.fillStyle = '#132639';
                    lines.forEach((line, i) => text(line, right - 7, y + 12 + i * 14, cellWidth - 14, 10, bold));
                    right -= cellWidth;
                });
                y += row.height;
            }

            const header = measure(headers, true);
            function drawHeader() {
                ctx.fillStyle = '#123456';
                text(name, width - margin, y + 8, tableWidth, 12, true);
                y += 21;
                draw(header, '#dbeafe', true);
            }

            const body = rows.length || footer ? rows : [['داده‌ای یافت نشد', ...headers.slice(1).map(() => '')]];
            const tableRows = footer ? [...body, footer] : body;
            if (y + 21 + header.height + measure(tableRows[0], !body.length).height > bottom) {
                finishPage();
                startPage();
            }
            drawHeader();
            tableRows.forEach((values, i) => {
                const isFooter = i === body.length;
                const row = measure(values, isFooter);
                if (y + row.height > bottom) {
                    finishPage();
                    startPage();
                    drawHeader();
                }
                draw(row, isFooter ? '#dbeafe' : i % 2 ? '#f1f5f9' : '#fff', isFooter);
            });
            y += 18;
        }
        finishPage();

        return pdfMake.createPdf({
            info: { title: report.title },
            pageSize: 'A4',
            pageOrientation: landscape ? 'landscape' : 'portrait',
            pageMargins: [0, 0, 0, 0],
            // Fit inside pdfmake's A4 page despite floating-point layout rounding.
            content: pages.map(page => ({ ...page, height: page.height - 1 }))
        });
    }

    function bind(container, getReport, status) {
        let busy = false;
        container.addEventListener('click', async event => {
            const button = event.target.closest('[data-report-format]');
            if (!button || busy) return;

            status.textContent = '';
            const format = button.dataset.reportFormat;
            busy = true;
            container.setAttribute('aria-busy', 'true');
            try {
                const report = getReport();
                if (!report) return;
                if (format === 'xlsx') {
                    XLSX.writeFile(workbook(report), report.title + '.xlsx');
                } else {
                    const pdfDocument = await pdf(report);
                    await new Promise(resolve => pdfDocument.download(report.title + '.pdf', resolve));
                }
            } catch (error) {
                console.error('Report export failed', error);
                status.textContent = 'ساخت فایل گزارش با خطا روبه‌رو شد. دوباره تلاش کنید.';
            } finally {
                busy = false;
                container.removeAttribute('aria-busy');
            }
        });
    }

    window.ReportExport = { bind, workbook, pdf };
})();
