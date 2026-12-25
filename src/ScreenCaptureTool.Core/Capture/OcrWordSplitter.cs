#nullable enable

using System;
using System.Collections.Generic;
using System.Text;

namespace ScreenCaptureTool.Core.Capture;

/// <summary>
/// 气泡 / 艺术字粘连词两层切分器（100% NativeAOT 安全，零外部依赖）：
/// 1) 几何层：依据 OCR 原始 CTC 帧间距在宽空白处补回被吞空格（通用所有拉丁语种）；
/// 2) 词典层：仅对纯全大写连续字母串（长度 ≥ 6、非混合大小写、非品牌白名单）执行 Viterbi 动态规划切分，
///    将如 <c>BEFOREI</c> → <c>BEFORE I</c>、<c>GRADUATEIWANT..</c> → <c>GRADUATE I WANT..</c> 还原，
///    并同步维护 <c>charEdges</c> 严格单调递增，不误切 <c>OctaneRender</c> / <c>yuSnip</c> / <c>CRYBABY</c>。
/// </summary>
public static class OcrWordSplitter
{
    private static readonly HashSet<string> KeepWholeWhitelist = new(StringComparer.Ordinal)
    {
        "POPMART", "CRYBABY", "YOUTUBE", "GITHUB", "WINDOWS", "ANDROID", "FIREFOX",
        "CHROME", "OPENAI", "GOOGLE", "IPHONE", "NETFLIX", "TIKTOK", "WECHAT",
        "ALIPAY", "TAOBAO", "BILIBILI", "NVIDIA", "SIMPLE", "REVIEW", "DIMOO",
        "LABUBU", "SKULLPANDA", "MOLLY", "HACIPUPU", "YUSNIP", "TWITTER", "FACEBOOK",
        "INSTAGRAM", "DISCORD", "TELEGRAM", "WHATSAPP", "SPOTIFY", "MICROSOFT",
        "AMAZON", "APPLE", "SAMSUNG", "XIAOMI", "HUAWEI", "TENCENT", "ALIBABA",
        "BYTEDANCE", "DEEPMIND", "GEMINI", "CLAUDE", "CHATGPT", "NOTION", "FIGMA",
        "CANVA", "PHOTOSHOP", "BLENDER", "OCTANE", "UNREAL", "CINEMA", "AUTOCAD",
    };

    // 精简高频英文词表（覆盖常见海报/气泡/UI/日常高频词汇；按词长与常见度给出权重，长词自然优于碎片）
    private static readonly string[] CoreWordsByFreq =
    {
        // 单字母合法词（仅允许 I / A）
        "I", "A",
        // 常见 2 字母词
        "TO", "OF", "IN", "IS", "IT", "ON", "AT", "BY", "OR", "AS", "AN", "BE", "DO", "GO", "NO", "SO", "UP",
        "WE", "MY", "HE", "ME", "US", "IF", "AM", "HI", "OK", "TV", "PC", "AI", "VR", "AR", "3D",
        // 常见 3 字母词
        "THE", "AND", "FOR", "YOU", "NOT", "BUT", "ALL", "CAN", "HER", "WAS", "ONE", "OUR", "OUT", "DAY",
        "GET", "HAS", "HIM", "HIS", "HOW", "MAN", "NEW", "NOW", "OLD", "SEE", "TWO", "WAY", "WHO", "BOY",
        "DID", "ITS", "LET", "PUT", "SAY", "SHE", "TOO", "USE", "BIG", "BOX", "BUY", "FUN", "GOT", "HOT",
        "JOB", "LOW", "OFF", "PAY", "SET", "TOP", "TRY", "WIN", "YES", "YET", "OWN", "RUN", "ADD", "AGE",
        "ASK", "BAD", "BAR", "BET", "BIT", "CAR", "CUP", "CUT", "END", "EYE", "FAR", "FEW", "FIT", "FIX",
        "FLY", "GOD", "GUY", "HIT", "ICE", "KEY", "KID", "LAW", "LAY", "LED", "LOT", "MAP", "MAY", "MIX",
        "MOM", "NET", "OIL", "PAD", "PEN", "PET", "PIC", "POP", "PRO", "RED", "ROW", "SAD", "SEA", "SIT",
        "SIX", "SKY", "SON", "SUN", "TAG", "TEA", "TEN", "TIE", "TIP", "TWO", "VAN", "VIP", "WAR", "WEB",
        "WHY", "WON", "YOU", "ZIP", "FAN", "APP", "ART", "BAG", "BED", "CAT", "DOG", "EAR", "EAT", "ERA",
        "HAT", "HUB", "INK", "JAM", "JOY", "LAB", "LOG", "MAD", "MAX", "MIN", "MUG", "NOW", "ODD", "ONE",
        "PAN", "PIE", "PIN", "POT", "RAW", "RAW", "SHY", "SIN", "SUM", "TAN", "TAX", "TIN", "TOY", "VIA",
        // 常见 4 字母词
        "THAT", "WITH", "HAVE", "THIS", "WILL", "YOUR", "FROM", "THEY", "KNOW", "WANT", "BEEN", "GOOD",
        "MUCH", "SOME", "TIME", "VERY", "WHEN", "COME", "HERE", "JUST", "LIKE", "LONG", "MAKE", "MANY",
        "MORE", "ONLY", "OVER", "SUCH", "TAKE", "THAN", "THEM", "WELL", "WERE", "WHAT", "ALSO", "BACK",
        "CALL", "CAME", "EACH", "EVEN", "FIND", "GIVE", "HAND", "HIGH", "KEEP", "LAST", "LEFT", "LIFE",
        "LIVE", "LOOK", "MADE", "MEAN", "MOST", "MOVE", "MUST", "NAME", "NEED", "NEXT", "ONCE", "OPEN",
        "PART", "PLAY", "REAL", "SAID", "SAME", "SEEM", "SHOW", "SIDE", "SURE", "TELL", "TURN", "USED",
        "WEEK", "WENT", "WORK", "YEAR", "AREA", "AWAY", "BEST", "BODY", "BOOK", "BOTH", "CARD", "CARE",
        "CASE", "CITY", "CLUB", "CODE", "COOL", "COPY", "COST", "CUTE", "DARK", "DATA", "DATE", "DEAL",
        "DEAR", "DEEP", "DONE", "DOOR", "DOWN", "DRAW", "DROP", "EASY", "EDIT", "ELSE", "EVER", "FACE",
        "FACT", "FAIL", "FAIR", "FALL", "FAST", "FEEL", "FILE", "FILL", "FILM", "FINE", "FIRE", "FIVE",
        "FLOW", "FOOD", "FORM", "FOUR", "FREE", "FULL", "GAME", "GIFT", "GIRL", "GLAD", "GOAL", "GOES",
        "GOLD", "GROW", "HAIR", "HALF", "HARD", "HEAD", "HEAR", "HELP", "HIDE", "HOLD", "HOME", "HOPE",
        "HOUR", "HUGE", "IDEA", "INFO", "INTO", "ITEM", "JOIN", "JUMP", "KIND", "KING", "KISS", "LAKE",
        "LAND", "LATE", "LEAD", "LESS", "LINE", "LINK", "LIST", "LOAD", "LOCK", "LOSE", "LOST", "LOVE",
        "LUCK", "MAIL", "MAIN", "MARK", "MEET", "MENU", "MIND", "MINI", "MISS", "MODE", "MOON", "MORE",
        "NEAR", "NEWS", "NICE", "NOTE", "ONCE", "OURS", "PACK", "PAGE", "PAID", "PAIR", "PARK", "PASS",
        "PAST", "PATH", "PEAK", "PICK", "PINK", "PLAN", "PLUS", "POST", "PULL", "PURE", "PUSH", "QUIT",
        "RACE", "RAIN", "RATE", "READ", "REST", "RICH", "RIDE", "RING", "RISE", "ROAD", "ROCK", "ROLE",
        "ROOM", "RULE", "SAFE", "SAID", "SALE", "SAVE", "SCAN", "SEAT", "SEEK", "SELF", "SELL", "SEND",
        "SHIP", "SHOP", "SHOT", "SIGN", "SING", "SITE", "SIZE", "SKIN", "SLOW", "SNAP", "SNOW", "SOFT",
        "SOLD", "SONG", "SOON", "SORT", "SOUL", "SPIN", "SPOT", "STAR", "STAY", "STEP", "STOP", "SUIT",
        "SWAP", "TALK", "TASK", "TEAM", "TECH", "TEST", "TEXT", "THAT", "THIN", "TILL", "TINY", "TIPS",
        "TONE", "TOOL", "TOUR", "TOWN", "TREE", "TRIP", "TRUE", "TYPE", "UNIT", "UPON", "USER", "VIEW",
        "VOTE", "WAIT", "WALK", "WALL", "WARM", "WASH", "WEAR", "WEST", "WIDE", "WIFE", "WILD", "WILL",
        "WIND", "WINE", "WISH", "WITH", "WORD", "ZERO", "ZONE", "ZOOM", "CAPS", "LIVE", "LOOK", "LOVE",
        // 常见 5 字母词
        "ABOUT", "ABOVE", "AFTER", "AGAIN", "ALLOW", "ALONG", "AMONG", "APPLY", "BEING", "BELOW", "BLACK",
        "BLIND", "BLOCK", "BOARD", "BONUS", "BRAND", "BREAK", "BRING", "BUILD", "BUYER", "CHECK", "CHILD",
        "CLASS", "CLEAN", "CLEAR", "CLICK", "CLOSE", "CLOUD", "COLOR", "COULD", "COUNT", "COVER", "CRAZY",
        "DAILY", "DANCE", "DOING", "DREAM", "DRESS", "DRINK", "DRIVE", "EARLY", "EARTH", "EMPTY", "ENJOY",
        "ENTER", "EQUAL", "ERROR", "EVENT", "EVERY", "EXTRA", "FIELD", "FINAL", "FIRST", "FLASH", "FOCUS",
        "FORCE", "FOUND", "FRAME", "FRESH", "FRONT", "FUNNY", "GAMES", "GIFTS", "GIVEN", "GIVES", "GOING",
        "GRADE", "GRAND", "GRANT", "GREAT", "GREEN", "GROUP", "GUESS", "GUIDE", "HAPPY", "HEART", "HEAVY",
        "HELLO", "HORSE", "HOTEL", "HOUSE", "HUMAN", "IDEAS", "IMAGE", "INDEX", "INNER", "INPUT", "ISSUE",
        "ITEMS", "JAPAN", "JOINT", "JUDGE", "KNOWN", "LABEL", "LARGE", "LATER", "LAUGH", "LAYER", "LEARN",
        "LEAVE", "LEGAL", "LEVEL", "LIGHT", "LIMIT", "LINKS", "LOCAL", "LOGIC", "LOWER", "LUCKY", "MAGIC",
        "MAJOR", "MAKER", "MARCH", "MATCH", "MAYBE", "MEDIA", "METAL", "MIGHT", "MODEL", "MONEY", "MONTH",
        "MOUSE", "MOVIE", "MUSIC", "NAMED", "NEEDS", "NEVER", "NIGHT", "NOISE", "NORTH", "NOTES", "NOVEL",
        "OFFER", "OFTEN", "OLDER", "ORDER", "OTHER", "OWNER", "PANEL", "PAPER", "PARTY", "PAUSE", "PEACE",
        "PHONE", "PHOTO", "PIECE", "PLACE", "PLAIN", "PLANE", "PLANT", "POINT", "POWER", "PRESS", "PRICE",
        "PRIDE", "PRINT", "PRIOR", "PRIZE", "PROOF", "PROUD", "QUICK", "QUIET", "QUITE", "QUOTE", "RADIO",
        "RANGE", "REACH", "READY", "REFER", "REPLY", "RESET", "RIGHT", "RIVER", "ROUND", "ROUTE", "ROYAL",
        "RULES", "SCALE", "SCENE", "SCORE", "SENSE", "SERVE", "SEVEN", "SHADE", "SHAPE", "SHARE", "SHARP",
        "SHEET", "SHELL", "SHIFT", "SHINE", "SHIRT", "SHORT", "SHOWN", "SHOWS", "SIGHT", "SINCE", "SKILL",
        "SLEEP", "SLIDE", "SMALL", "SMART", "SMILE", "SMOKE", "SOLID", "SOLVE", "SORRY", "SOUND", "SOUTH",
        "SPACE", "SPARE", "SPEAK", "SPEED", "SPEND", "SPLIT", "SPORT", "STACK", "STAFF", "STAGE", "STAND",
        "START", "STATE", "STEAM", "STEEL", "STICK", "STILL", "STOCK", "STONE", "STORE", "STORM", "STORY",
        "STUDY", "STYLE", "SUGAR", "SUPER", "SWEET", "TABLE", "TAKEN", "TASTE", "TEACH", "TERMS", "THANK",
        "THEME", "THERE", "THESE", "THICK", "THING", "THINK", "THIRD", "THOSE", "THREE", "THROW", "TIGHT",
        "TIMES", "TITLE", "TODAY", "TOKEN", "TOPIC", "TOTAL", "TOUCH", "TOWER", "TRACK", "TRADE", "TRAIN",
        "TREND", "TRIAL", "TRUCK", "TRULY", "TRUST", "TRUTH", "TWICE", "UNDER", "UNION", "UNITY", "UNTIL",
        "UPPER", "USAGE", "USERS", "USING", "USUAL", "VALID", "VALUE", "VIDEO", "VISIT", "VOICE", "WATCH",
        "WATER", "WHEEL", "WHERE", "WHICH", "WHILE", "WHITE", "WHOLE", "WHOSE", "WOMAN", "WOMEN", "WORLD",
        "WORRY", "WORTH", "WOULD", "WRITE", "WRONG", "YEARS", "YOUNG", "YOURS", "YOUTH",
        // 常见 6+ 字母词（海报/毕业/活动/日常/产品高频）
        "BEFORE", "GRADUATE", "GRADUATION", "CONCERT", "SUNSET", "SERIES", "PENDANT", "REWARD", "WINNER",
        "WINNERS", "FOLLOW", "COMMENT", "RANDOM", "RANDOMLY", "PEOPLE", "PERSON", "MEMBER", "MEMBERS",
        "CHANCE", "CHALLENGE", "MEMORY", "MEMORIES", "FRIEND", "FRIENDS", "FRIENDSHIP", "MOMENT", "MOMENTS",
        "FUTURE", "ALWAYS", "AROUND", "BECOME", "BETTER", "BEYOND", "BRIGHT", "BUNDLE", "BUNDLES", "BUTTON",
        "CAMERA", "CENTER", "CHANGE", "CHOICE", "CHOOSE", "CIRCLE", "CLIENT", "CLOSED", "COFFEE", "COLORS",
        "COMING", "COMMON", "COOKIE", "CREATE", "CREDIT", "CUSTOM", "DESIGN", "DETAIL", "DEVICE", "DIRECT",
        "DOCTOR", "DOUBLE", "DURING", "EDITOR", "EFFECT", "EFFORT", "ENABLE", "ENDING", "ENERGY", "ENGINE",
        "ENOUGH", "ENSURE", "ENTIRE", "ESCAPE", "EVENTS", "EXCEPT", "EXPAND", "EXPECT", "EXPERT", "EXPORT",
        "FAMILY", "FAMOUS", "FASTER", "FATHER", "FIGURE", "FILTER", "FINISH", "FLIGHT", "FLOWER", "FOLDER",
        "FORGET", "FORMAT", "FRIEND", "GALAXY", "GARDEN", "GENDER", "GLOBAL", "GROUND", "GROWTH", "HANDLE",
        "HAPPEN", "HAVING", "HEADER", "HEALTH", "HIDDEN", "HIGHER", "HOLDER", "HOLIDAY", "HONEST", "IMPORT",
        "INCOME", "INSIDE", "INTENT", "INVITE", "ISLAND", "ITSELF", "LAUNCH", "LAYOUT", "LEADER", "LENGTH",
        "LESSON", "LETTER", "LIGHTS", "LIKELY", "LINKED", "LISTEN", "LITTLE", "LIVING", "LOCKED", "LONGER",
        "MAKING", "MANAGE", "MANUAL", "MARKET", "MASTER", "MATTER", "MEDIUM", "MENTAL", "METHOD", "MIDDLE",
        "MINUTE", "MOBILE", "MODERN", "MODULE", "MODIFY", "MOMENT", "MOTHER", "MOTION", "MOVING", "MYSELF",
        "NATION", "NATURE", "NEARBY", "NEARLY", "NORMAL", "NOTICE", "NUMBER", "OBJECT", "OFFICE", "OFFSET",
        "ONLINE", "OPENED", "OPTION", "ORANGE", "ORIGIN", "OUTPUT", "PARENT", "PEOPLE", "PERIOD", "PERMIT",
        "PHRASE", "PICKED", "PLANET", "PLAYER", "PLEASE", "PLENTY", "POCKET", "POLICY", "POSTER", "POWERS",
        "PREFER", "PRETTY", "PROFIT", "PROMPT", "PROPER", "PUBLIC", "PURPLE", "QUOTED", "RADIUS", "RAISED",
        "RATING", "READER", "REALLY", "REASON", "RECENT", "RECORD", "REDUCE", "REGION", "REMAIN", "REMOTE",
        "REMOVE", "RENDER", "REPAIR", "REPEAT", "REPORT", "RESULT", "RETAIL", "RETURN", "REVIEW", "REWARDS",
        "RIGHTS", "ROTATE", "SAFETY", "SAMPLE", "SAVING", "SCHOOL", "SCREEN", "SCRIPT", "SCROLL", "SEARCH",
        "SEASON", "SECOND", "SECRET", "SECURE", "SELECT", "SELLER", "SENIOR", "SERIAL", "SERVER", "SETTLE",
        "SHADOW", "SHARED", "SHOWER", "SIGNAL", "SIGNED", "SILVER", "SIMPLE", "SINGLE", "SISTER", "SLIDER",
        "SMOOTH", "SOCIAL", "SOURCE", "SPEECH", "SPIRIT", "SPRING", "SQUARE", "STABLE", "STATUS", "STREAM",
        "STREET", "STRICT", "STRIKE", "STRING", "STRONG", "STUDIO", "SUBMIT", "SUBTLE", "SUMMER", "SUPPLY",
        "SURELY", "SWITCH", "SYMBOL", "SYSTEM", "TABLET", "TARGET", "TAKING", "THANKS", "THEORY", "THINGS",
        "THIRTY", "THREAD", "TICKET", "TIMING", "TOGGLE", "TRAVEL", "TRYING", "TUNNEL", "UNIQUE", "UNLOCK",
        "UPDATE", "UPLOAD", "USEFUL", "VALLEY", "VECTOR", "VENDOR", "VERIFY", "VISUAL", "VOLUME", "WAITED",
        "WALKED", "WANTED", "WARMER", "WEAPON", "WEEKLY", "WEIGHT", "WELCOME", "WINDOW", "WINTER", "WITHIN",
        "WONDER", "WORKER", "WRITER", "YELLOW", "ABSOLUTE", "ACTIVITY", "ACTUALLY", "ADVANCED", "ANNOUNCED",
        "ANYTHING", "APPROACH", "AVAILABLE", "BEAUTIFUL", "BEGINNING", "BEGINNINGS", "BIRTHDAY", "BUSINESS",
        "CALENDAR", "CAMPAIGN", "CATEGORY", "CELEBRATE", "CERTAINLY", "CHARACTER", "CHECKOUT", "COLLECTION",
        "COMBINED", "COMPLETE", "COMPUTER", "CONCEPTS", "CONDITION", "CONTESTS", "CONTINUE", "CONTROLS",
        "CREATIVE", "CUSTOMER", "DECISION", "DELIVERY", "DESIGNED", "DISCOUNT", "DISCOVER", "DOWNLOAD",
        "ELEMENTS", "EVERYDAY", "EVERYONE", "EXCHANGE", "EXCITING", "EXCLUSIVE", "EXPECTED", "EXPERIENCE",
        "FAVORITE", "FEATURED", "FEEDBACK", "FESTIVAL", "FOLLOWING", "FUNCTION", "GENERATE", "GIVEAWAY",
        "GOODBYE", "HAPPINESS", "IMPORTANT", "INCLUDING", "INCREASE", "INTEREST", "LANGUAGE", "LEARNING",
        "LIGHTING", "LIMITED", "LOCATION", "MATERIAL", "MESSAGES", "MILESTONE", "NATIONAL", "OFFICIAL",
        "ORIGINAL", "PASSWORD", "PERSONAL", "PICTURES", "PLATFORM", "PLEASURE", "POSITION", "POSITIVE",
        "POSSIBLE", "POWERFUL", "PRACTICE", "PREVIOUS", "PRIORITY", "PRODUCTS", "PROGRESS", "PROJECTS",
        "PURCHASE", "QUALIFY", "QUESTION", "RECEIVED", "REGISTER", "RELEASED", "REMEMBER", "REQUIRED",
        "RESEARCH", "RESERVES", "RESOURCE", "RESPONSE", "SCHEDULE", "SECURITY", "SELECTED", "SENTENCE",
        "SERVICES", "SETTINGS", "SHIPPING", "SHOPPING", "SHORTCUT", "SOFTWARE", "SOLUTION", "SOMETHING",
        "SPECIALS", "SPECIFIC", "STANDARD", "STARTING", "STRATEGY", "STRENGTH", "STUDENTS", "SURPRISE",
        "TEMPLATE", "TERMINAL", "TEXTBOOK", "THINKING", "THOUGHTS", "THOUSAND", "TOGETHER", "TOMORROW",
        "TRAINING", "TRANSFER", "TUTORIAL", "ULTIMATE", "UNLIMITED", "UPCOMING", "VACATION", "VARIABLE",
        "VERTICAL", "WORKFLOW", "WORKSHOP", "YOURSELF", "SPECIAL", "AMAZING", "AWESOME", "FOREVER",
        "INSTANT", "MESSAGE", "MINUTES", "NOTHING", "PACKAGE", "PARTNER", "PAYMENT", "PERFECT", "PICTURE",
        "POPULAR", "PRESENT", "PRIVACY", "PROBLEM", "PROCESS", "PRODUCT", "PROFILE", "PROGRAM", "PROJECT",
        "PROMISE", "PROTECT", "PROVIDE", "PUBLISH", "PURPOSE", "QUALITY", "QUARTER", "QUICKLY", "READING",
        "RECEIVE", "REFRESH", "REGULAR", "RELEASE", "REPLACE", "REQUEST", "RESERVE", "RESPECT", "RESULTS",
        "RUNNING", "SAVINGS", "SCIENCE", "SECTION", "SEGMENT", "SELLING", "SENDING", "SERIOUS", "SERVICE",
        "SESSION", "SETTING", "SEVERAL", "SHARING", "SHOWING", "SIMILAR", "SITTING", "SMILING", "SOCIETY",
        "SOLVING", "SOMEONE", "SPEAKER", "STARTED", "STATION", "STAYING", "STORAGE", "STUDENT", "SUBJECT",
        "SUCCESS", "SUGGEST", "SUPPORT", "SURFACE", "SURVEYS", "TEACHER", "TESTING", "TEXTURE", "THERAPY",
        "THROUGH", "TONIGHT", "TOTALLY", "TOUCHED", "TRADING", "TRAFFIC", "TREATED", "TROUBLE", "TWITTER",
        "TYPICAL", "UNIFORM", "UNKNOWN", "UPDATES", "UPGRADE", "UTILITY", "VERSION", "VERSION", "VIRTUAL",
        "VISIBLE", "WAITING", "WALKING", "WARNING", "WEATHER", "WEBSITE", "WEDDING", "WEEKEND", "WELCOME",
        "WESTERN", "WHETHER", "WINNING", "WISHES", "WITHOUT", "WORKING", "WRITING", "WRITTEN", "BELIEVE",
        "BENEFIT", "BETWEEN", "BROTHER", "CAMERAS", "CAPTURE", "CAREFUL", "CENTRAL", "CERTAIN", "CHAPTER",
        "CHARITY", "CHECKED", "CHICKEN", "CHOICES", "CLASSES", "CLASSIC", "CLEANER", "CLEARLY", "CLIMATE",
        "CLOTHES", "COLLECT", "COLLEGE", "COMBINE", "COMFORT", "COMMAND", "COMMENT", "COMPARE", "COMPANY",
        "CONCEPT", "CONCERN", "CONFIRM", "CONNECT", "CONTACT", "CONTENT", "CONTEST", "CONTEXT", "CONTROL",
        "COOKING", "CORRECT", "COUNTRY", "COUPLES", "COURSES", "COVERED", "CREATED", "CULTURE", "CURATED",
        "CURRENT", "CUSTOMS", "DEFAULT", "DELIVER", "DESKTOP", "DETAILS", "DEVELOP", "DIGITAL", "DISPLAY",
        "DIVORCE", "DRAWING", "DRIVING", "EDITION", "ELEMENT", "EMOTION", "ENABLING", "ENDLESS", "ENGLISH",
        "ENHANCE", "EVENING", "EXACTLY", "EXAMPLE", "EXCITED", "EXECUTE", "EXHIBIT", "EXPLAIN", "EXPLORE",
        "EXPRESS", "EXTREME", "FACTORY", "FASHION", "FEATURE", "FEELING", "FICTION", "FINALLY", "FINDING",
        "FITNESS", "FLOWERS", "FOCUSED", "FOREIGN", "FORMULA", "FORTUNE", "FORWARD", "FREEDOM", "GALLERY",
        "GENERAL", "GENUINE", "GETTING", "GLASSES", "GOODS", "GOVERNS", "GRAPHIC", "GREATER", "GROWING",
        "GUARANTEE", "GUESTS", "HANDLED", "HEADING", "HEARING", "HELPFUL", "HELPING", "HISTORY", "HOLDING",
        "HOLIDAY", "HONORED", "HOPEFUL", "HOWEVER", "HUNDRED", "HUSBAND", "IMAGINE", "IMPROVE", "INCLUDE",
        "INITIAL", "INSPIRE", "INSTALL", "INSTEAD", "JEWELRY", "JOINING", "JOURNAL", "JOURNEY", "KEEPING",
        "KITCHEN", "LANDING", "LARGEST", "LEADING", "LEARNED", "LETTERS", "LIBRARY", "LICENSE", "LIMITED",
        "LISTING", "LOOKING", "MACHINE", "MAGICAL", "MANAGER", "MARKETS", "MARRIED", "MAXIMUM", "MEANING",
        "MEASURE", "MEETING", "MEMBERS", "MENTION", "MESSAGE", "MILLION", "MINIMUM", "MISSING", "MISSION",
        "MIXTURE", "MONITOR", "MONTHLY", "MORNING", "NATURAL", "NEITHER", "NETWORK", "NEWBIES", "NUMBERS",
        "OFFLINE", "OPENING", "OPERATE", "OPINION", "OPTIONS", "ORDERED", "OUTDOOR", "OUTLINE", "OUTSIDE",
        "OVERALL", "PACKAGE", "PAINTED", "PARKING", "PARTIAL", "PARTIES", "PASSION", "PATIENT", "PATTERN",
        "PAYING", "PENALTY", "PENDING", "PERFECT", "PERFORM", "PERHAPS", "PERSONS", "PHOTOs", "PLANNER",
        "PLAYING", "PLEASED", "POINTER", "POSTERS", "POWERED", "PREPARE", "PREVIEW", "PRICING", "PRIMARY",
        "PRINTER", "PRIVATE", "PROCESS", "PROFILE", "PROMOTE", "PROPOSE", "PULLING", "PUSHING", "PUTTING",
        "QUIETLY", "RAINBOW", "RECORDS", "RELATED", "RELEASE", "RELIABLE", "REPAIRS", "REPLIES", "REPORTS",
        "REQUIRE", "RESPECT", "RESTORE", "RESULTS", "RETURNS", "REVENUE", "REVERSE", "REVIEWS", "RUNNING",
        "SAMPLES", "SANDBOX", "SCANNED", "SCHOLAR", "SCREENS", "SCRIPTS", "SEASONS", "SECONDS", "SEEKING",
        "SELLERS", "SENDING", "SESSIONS", "SETTING", "SHALLOW", "SHAPING", "SHELTER", "SHINING", "SHORTLY",
        "SIGNING", "SILENCE", "SIMPLER", "SINGING", "SKILLS", "SMALLER", "SMARTER", "SNAPPED", "SOCIETY",
        "SOLUTIONS", "SOMEDAY", "SPECIES", "SPONSOR", "STADIUM", "STARTER", "STARTED", "STATING", "STAYING",
        "STICKER", "STOPPED", "STORAGE", "STORIES", "STRANGE", "STRETCH", "STUDIED", "STYLISH", "SUMMARY",
        "SUMMIT", "SUNRISE", "SUPPORT", "SUPPOSE", "SURFACE", "SURVIVE", "SWIPE", "SYMBOLS", "SYSTEMS",
        "TACTICS", "TALKING", "TEACHER", "TEENAGE", "TELLING", "TENSION", "TESTING", "TEXTING", "THEATER",
        "THEREOF", "THICKER", "THINNER", "THOUGHT", "THREADS", "TICKETS", "TIMELINE", "TODAY", "TONIGHT",
        "TOOLBAR", "TOOLTIP", "TOWARDS", "TRACKED", "TRAILER", "TRAINER", "TREASURE", "TRENDING", "TRIGGER",
        "TRUSTED", "TURNING", "UNABLE", "UNIFORM", "UPDATED", "UPGRADE", "UPLOADS", "URGENT", "USUALLY",
        "UTILITY", "VACATION", "VARIETY", "VARIOUS", "VEHICLE", "VICTORY", "VIEWING", "VILLAGE", "VISIBLE",
        "VISITOR", "VISUALS", "WISHING", "WITNESS", "WONDERFUL", "WORKERS", "WORKOUT", "WRITERS", "YOUTUBE",
    };

    private static readonly Dictionary<string, double> WordLogScores = BuildWordScores();

    private static Dictionary<string, double> BuildWordScores()
    {
        var map = new Dictionary<string, double>(CoreWordsByFreq.Length, StringComparer.Ordinal);
        for (int i = 0; i < CoreWordsByFreq.Length; i++)
        {
            string w = CoreWordsByFreq[i].ToUpperInvariant();
            if (w.Length == 0 || map.ContainsKey(w)) continue;
            // 按词长奖励 + 轻微频次先验：确保长词（BEFORE + I）稳定压过碎切（BE + FOR + E + I）
            double score = w.Length switch
            {
                1 => -4.2,
                2 => -2.3,
                3 => -1.3,
                4 => -0.6,
                5 => 0.1,
                6 => 0.8,
                7 => 1.4,
                _ => 1.9 + (w.Length - 8) * 0.25,
            };
            map[w] = score;
        }
        return map;
    }

    /// <summary>
    /// 几何层：根据 CTC 原始帧区间 <paramref name="runs"/>，在明显宽于常规字距的空白处补回被吞空格。
    /// 若插入了空格，会同步向 <paramref name="runs"/> 写入合成空格帧区间，保证后续 <c>CharEdgesFromRuns</c> 一一对应。
    /// </summary>
    public static void InsertSpacesFromRuns(ref string text, List<(int Start, int End)>? runs)
    {
        if (string.IsNullOrEmpty(text) || runs == null || runs.Count != text.Length || text.Length < 4)
            return;

        // 统计已有拉丁相邻字间的帧间距中位数
        var gaps = new List<int>(runs.Count);
        for (int i = 0; i < text.Length - 1; i++)
        {
            if (IsAsciiOrExtendedLatinLetter(text[i]) && IsAsciiOrExtendedLatinLetter(text[i + 1]))
            {
                int g = Math.Max(0, runs[i + 1].Start - runs[i].End);
                gaps.Add(g);
            }
        }
        if (gaps.Count < 3) return;
        gaps.Sort();
        int medGap = gaps[gaps.Count / 2];
        bool hasSpaces = text.IndexOf(' ') >= 0;
        int threshold = hasSpaces
            ? Math.Max(5, (int)Math.Ceiling(Math.Max(1, medGap) * 3.2))
            : Math.Max(4, (int)Math.Ceiling(Math.Max(1, medGap) * 3.0));

        List<int>? insertAt = null;
        for (int i = 0; i < text.Length - 1; i++)
        {
            if (!IsAsciiOrExtendedLatinLetter(text[i]) || !IsAsciiOrExtendedLatinLetter(text[i + 1]))
                continue;
            int g = runs[i + 1].Start - runs[i].End;
            if (g < threshold) continue;

            // 提取当前连续字母词，避免将已知完整英文词或短词（如 own / way）拆断
            int tStart = i;
            while (tStart > 0 && IsAsciiOrExtendedLatinLetter(text[tStart - 1])) tStart--;
            int tEnd = i + 1;
            while (tEnd + 1 < text.Length && IsAsciiOrExtendedLatinLetter(text[tEnd + 1])) tEnd++;
            int tLen = tEnd - tStart + 1;
            if (hasSpaces && tLen < 6) continue;
            string tokenUpper = text.Substring(tStart, tLen).ToUpperInvariant();
            if (WordLogScores.ContainsKey(tokenUpper) || KeepWholeWhitelist.Contains(tokenUpper)) continue;

            (insertAt ??= new List<int>()).Add(i + 1);
        }
        if (insertAt == null || insertAt.Count == 0) return;

        var sb = new StringBuilder(text.Length + insertAt.Count);
        var newRuns = new List<(int Start, int End)>(runs.Count + insertAt.Count);
        int ptr = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (ptr < insertAt.Count && insertAt[ptr] == i)
            {
                int prevEnd = runs[i - 1].End;
                int nextStart = runs[i].Start;
                int mid = (prevEnd + nextStart) / 2;
                newRuns.Add((mid, Math.Max(mid + 1, nextStart)));
                sb.Append(' ');
                ptr++;
            }
            sb.Append(text[i]);
            newRuns.Add(runs[i]);
        }

        text = sb.ToString();
        runs.Clear();
        runs.AddRange(newRuns);
    }

    /// <summary>
    /// 词典层：将纯全大写粘连英语艺术字（如 <c>BEFOREI</c>、<c>GRADUATEIWANT..</c>）切分为自然词组，
    /// 并同步在 <paramref name="charEdges"/> 中插入严格单调递增的插值刀口。
    /// </summary>
    public static string NormalizeGluedWords(string text, ref float[]? charEdges)
    {
        if (string.IsNullOrEmpty(text) || text.Length < 6)
            return text;

        var sb = new StringBuilder(text.Length + 8);
        bool hasEdges = charEdges != null && charEdges.Length == text.Length + 1;
        List<float>? newEdges = hasEdges ? new List<float>(charEdges!.Length + 8) : null;
        if (newEdges != null) newEdges.Add(charEdges![0]);

        bool changed = false;
        int i = 0;
        while (i < text.Length)
        {
            if (text[i] >= 'A' && text[i] <= 'Z')
            {
                int start = i;
                while (i < text.Length && text[i] >= 'A' && text[i] <= 'Z')
                    i++;
                int end = i;
                int len = end - start;

                // 仅针对被非字母包围的纯全大写长串 [A-Z]{6,32} 触发；跳过 @账号 / URL / 驼峰混合词
                bool leftClean = start == 0 || (!char.IsLetter(text[start - 1]) && text[start - 1] != '@' && text[start - 1] != '/' && text[start - 1] != '.');
                bool rightClean = end == text.Length || !char.IsLetter(text[end]);

                if (len is >= 6 and <= 32 && leftClean && rightClean)
                {
                    string token = text.Substring(start, len);
                    if (!WordLogScores.ContainsKey(token) && !KeepWholeWhitelist.Contains(token))
                    {
                        var split = TrySplitAllCapsToken(token);
                        if (split is { Count: >= 2 })
                        {
                            changed = true;
                            int localCursor = 0;
                            for (int p = 0; p < split.Count; p++)
                            {
                                string part = split[p];
                                if (p > 0)
                                {
                                    sb.Append(' ');
                                    if (newEdges != null)
                                    {
                                        float leftEdge = charEdges![start + localCursor];
                                        float prev = newEdges[^1];
                                        float next = start + localCursor + 1 < charEdges.Length ? charEdges[start + localCursor + 1] : leftEdge + 1f;
                                        float mid = Math.Max(prev + 0.01f, Math.Min(leftEdge, (prev + next) * 0.5f));
                                        newEdges.Add(mid);
                                    }
                                }
                                for (int k = 0; k < part.Length; k++)
                                {
                                    sb.Append(part[k]);
                                    localCursor++;
                                    if (newEdges != null)
                                    {
                                        float e = charEdges![start + localCursor];
                                        newEdges.Add(Math.Max(newEdges[^1] + 0.01f, e));
                                    }
                                }
                            }
                            continue;
                        }
                    }
                }

                for (int j = start; j < end; j++)
                {
                    sb.Append(text[j]);
                    if (newEdges != null)
                    {
                        float e = charEdges![j + 1];
                        newEdges.Add(Math.Max(newEdges[^1] + 0.01f, e));
                    }
                }
            }
            else
            {
                sb.Append(text[i]);
                i++;
                if (newEdges != null)
                {
                    float e = charEdges![i];
                    newEdges.Add(Math.Max(newEdges[^1] + 0.01f, e));
                }
            }
        }

        if (!changed) return text;

        if (newEdges != null && newEdges.Count == sb.Length + 1)
            charEdges = newEdges.ToArray();
        else
            charEdges = null;

        return sb.ToString();
    }

    private static List<string>? TrySplitAllCapsToken(string token)
    {
        int n = token.Length;
        var dp = new double[n + 1];
        var prev = new int[n + 1];
        Array.Fill(dp, double.NegativeInfinity);
        Array.Fill(prev, -1);
        dp[0] = 0.0;

        const double SplitPenalty = 2.1;

        for (int i = 0; i < n; i++)
        {
            if (double.IsNegativeInfinity(dp[i])) continue;
            int maxLen = Math.Min(14, n - i);
            for (int len = 1; len <= maxLen; len++)
            {
                string sub = token.Substring(i, len);
                if (!WordLogScores.TryGetValue(sub, out double wScore)) continue;
                double cand = dp[i] + wScore - (i > 0 ? SplitPenalty : 0.0);
                if (cand > dp[i + len])
                {
                    dp[i + len] = cand;
                    prev[i + len] = i;
                }
            }
        }

        if (prev[n] < 0) return null;

        var parts = new List<string>();
        int cur = n;
        while (cur > 0)
        {
            int p = prev[cur];
            parts.Add(token.Substring(p, cur - p));
            cur = p;
        }
        parts.Reverse();

        if (parts.Count < 2) return null;

        int singleCount = 0;
        int multiCount = 0;
        foreach (var p in parts)
        {
            if (p.Length == 1) singleCount++;
            else multiCount++;
        }

        double avgLen = n / (double)parts.Count;
        if (avgLen < 2.0) return null;
        if (singleCount > multiCount || (singleCount == multiCount && avgLen < 3.0)) return null;

        return parts;
    }

    private static bool IsAsciiOrExtendedLatinLetter(char c)
    {
        int cp = c;
        return (c >= 'a' && c <= 'z')
            || (c >= 'A' && c <= 'Z')
            || (cp >= 0x00C0 && cp <= 0x024F)
            || (cp >= 0x1E00 && cp <= 0x1EFF);
    }
}
