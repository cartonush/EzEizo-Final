package il.ezeizo;

import com.healthmarketscience.jackcess.Database;
import com.healthmarketscience.jackcess.DatabaseBuilder;
import java.nio.file.Files;
import java.nio.file.Path;

public final class CreateAccess {
    public static void main(String[] args) throws Exception {
        if (args.length != 1) throw new IllegalArgumentException("Expected path to EzEizo.accdb");
        Path target = Path.of(args[0]).toAbsolutePath();
        Files.createDirectories(target.getParent());
        if (Files.exists(target)) throw new IllegalStateException("Refusing to replace an existing database");
        try (Database db = new DatabaseBuilder(target).setFileFormat(Database.FileFormat.V2019).create()) {
            System.out.println("Created " + target);
        }
    }
}
