// Seoyon E-hwa Auburn SPC 화면 공통 스크립트 (웹·MAUI 공용). 지금은 파일 내려받기 하나뿐.
window.spc = window.spc || {};

// 엑셀이 한글·특수문자를 바로 읽도록 UTF-8 BOM 을 붙여 CSV 로 내려받는다
window.spc.download = function (fileName, text, mime) {
    const blob = new Blob(["﻿", text], { type: mime || "text/csv;charset=utf-8" });
    const url = URL.createObjectURL(blob);
    const a = document.createElement("a");
    a.href = url;
    a.download = fileName;
    document.body.appendChild(a);
    a.click();
    a.remove();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
};
