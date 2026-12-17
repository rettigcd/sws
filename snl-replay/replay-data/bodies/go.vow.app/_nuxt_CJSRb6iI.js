//# allFunctionsCalledOnLoad
import{st as e}from"./DjbFuHng.js";function t(t){if(!t)return``;if(t.startsWith(`+`))return t;let n=e(t,{regionCode:`US`});return n.valid?n.number.e164:t}export{t};