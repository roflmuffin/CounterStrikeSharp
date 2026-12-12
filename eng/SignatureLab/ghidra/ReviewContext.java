import java.nio.file.Files;
import java.nio.file.Path;
import java.util.*;
import com.google.gson.Gson;
import ghidra.app.decompiler.*;
import ghidra.app.decompiler.component.DecompilerUtils;
import ghidra.app.script.GhidraScript;
import ghidra.program.model.address.Address;
import ghidra.program.model.listing.Function;

public class ReviewContext extends GhidraScript {
    private final DecompInterface decompiler = new DecompInterface();

    @Override
    public void run() throws Exception {
        var args = getScriptArgs();
        var output = new TreeMap<String, Object>();
        try {
            if (!decompiler.openProgram(currentProgram))
                throw new IllegalStateException(decompiler.getLastMessage());
            for (var request : Files.readAllLines(Path.of(args[0]))) {
                monitor.checkCancelled();
                var rva = request.split(" ")[0];
                try {
                    var site = currentProgram.getImageBase().add(Long.decode(rva));
                    output.put(rva, context(site, request.endsWith(" interior")));
                } catch (Exception error) {
                    output.put(rva, Map.of("error", error.toString()));
                }
            }
            Files.writeString(Path.of(args[1]), new Gson().toJson(output));
        } finally {
            decompiler.dispose();
        }
    }

    private Map<String, Object> context(Address site, boolean interior) throws Exception {
        Function fn = getFunctionContaining(site);
        if (fn == null && interior) {
            // Try a padded function boundary and require its control flow to reach the match.
            for (int i = 1; i < 4096; i++) {
                var addr = site.subtract(i);
                if ((addr.getOffset() & 15) != 0 || getByte(addr.subtract(1)) != (byte)0xcc ||
                    getByte(addr) == (byte)0xcc) continue;
                disassemble(addr);
                createFunction(addr, null);
                fn = getFunctionContaining(site);
                break;
            }
        }
        boolean fragment = fn == null && interior;
        if (getInstructionAt(site) == null) disassemble(site);
        if (fn == null) fn = createFunction(site, null);
        if (fn == null) throw new IllegalStateException("No function could be reconstructed");
        var result = decompiler.decompileFunction(fn, 12, monitor);
        if (!result.decompileCompleted() || result.getCCodeMarkup() == null)
            throw new IllegalStateException(result.getErrorMessage());

        var lines = new ArrayList<String>();
        int focus = -1;
        long distance = Long.MAX_VALUE;
        for (ClangLine line : DecompilerUtils.toLines(result.getCCodeMarkup())) {
            var text = new StringBuilder(line.getIndentString());
            for (var token : line.getAllTokens()) {
                text.append(token.getText());
                var addr = token.getMinAddress();
                if (addr == null && token.getPcodeOp() != null)
                    addr = token.getPcodeOp().getSeqnum().getTarget();
                if (addr == null || !fn.getBody().contains(addr)) continue;
                long delta = Math.abs(site.subtract(addr));
                if (delta < distance) {
                    focus = lines.size();
                    distance = delta;
                }
            }
            lines.add(text.toString().stripTrailing());
        }
        boolean entry = site.equals(fn.getEntryPoint());
        if (lines.isEmpty()) throw new IllegalStateException("Empty decompilation");
        if (entry) {
            focus = 0;
            while (focus + 1 < lines.size() && (lines.get(focus).isBlank() || lines.get(focus).startsWith("/*")))
                focus++;
        }
        int start = Math.max(0, focus - 24);
        int end = Math.min(lines.size(), Math.max(48, focus + 36));
        var instruction = getInstructionAt(site);
        return Map.of("lines", lines.subList(start, end), "start", start, "total", lines.size(),
            "focus", focus - start, "instruction", instruction == null ? "" : instruction.toString(),
            "mapping", fragment ? "Fragment" : entry ? "Function entry" :
                distance == 0 ? "Matched instruction" : focus < 0 ? "Unmapped" : "Nearest mapped line");
    }
}
